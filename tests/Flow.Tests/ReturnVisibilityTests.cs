using Flow.Analysis;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class ReturnVisibilityTests
{
    [TestMethod]
    [DataRow("42", false)]
    [DataRow("Property", false)]
    [DataRow("new object()", false)]
    [DataRow("nameof(Read)", false)]
    [DataRow("(System.Func<int>)Read", false)]
    [DataRow("(System.Func<int>)(() => Read())", false)]
    [DataRow("1 + Read()", true)]
    public void CSharpShowsReturnOnlyWhenItsValueCallsAMethod(string value, bool invokes)
    {
        var source = $"class Demo {{ int Read() => 1; int Property => 2; object Run() {{ return {value}; }} }}";
        var file = AnalysisTests.File(source);
        var graph = file.Analyze(file.Methods.Single(item => item.Name == "Run").Id);
        Assert.AreEqual(invokes, graph.Nodes.Any(node => node.Label == "return"));
        Assert.AreEqual(invokes, graph.Nodes.Any(node => node.TargetMethod == file.Methods.Single(item => item.Name == "Read").Id));
        if (invokes)
        {
            var transfer = graph.Nodes.Single(node => node.Label == "return");
            Assert.AreEqual($"return {value};", source.Substring(transfer.Source!.Offset, transfer.Source.Length));
            var call = graph.Nodes.Single(node => node.Kind == NodeKind.Call);
            Assert.AreEqual(transfer.Id, graph.Edges.Single(edge => edge.From == call.Id).To);
            Assert.AreEqual(graph.Nodes.Single(node => node.Kind == NodeKind.End).Id,
                graph.Edges.Single(edge => edge.From == transfer.Id).To);
        }
    }

    [TestMethod]
    [DataRow("function read() { return (load); }", false)]
    [DataRow("function read() { return () => load(); }", false)]
    [DataRow("function read() { return; }", false)]
    [DataRow("function read() { return 1 + load(); }", true)]
    [DataRow("const read = () => 0;", false)]
    [DataRow("const read = () => load();", true)]
    public void ScriptAndArrowReturnsKeepOnlyInvokedFunctions(string declaration, bool invokes)
    {
        var page = new RazorSourceFile($"<script>function load() {{return 0;}} {declaration}</script>", Path.GetFullPath("Returns.cshtml"));
        var graph = page.Analyze(page.Entries.Single(item => item.Name == "read").Id);
        Assert.AreEqual(invokes, graph.Nodes.Any(node => node.Label.StartsWith("return", StringComparison.Ordinal)));
        var load = page.Entries.Single(item => item.Name == "load");
        Assert.AreEqual(invokes, graph.Nodes.Any(node => node.TargetMethod == load.Id && node.TargetFilePath == page.FilePath));
    }

    [TestMethod]
    public void ServerReturnWithAnInvocationKeepsItsOriginalSourceRange()
    {
        const string source = "@if (Model.Ready) { return Finish(); }";
        var page = new RazorSourceFile(source, Path.GetFullPath("Finish.cshtml"));
        var graph = page.Analyze(-1);
        var transfer = graph.Nodes.Single(node => node.Kind == NodeKind.Transfer && node.Label == "return Finish();");
        Assert.AreEqual(page.FilePath, transfer.Source!.FilePath);
        Assert.AreEqual("return Finish();", source.Substring(transfer.Source.Offset, transfer.Source.Length));
        var edge = graph.Edges.Single(edge => edge.From == transfer.Id);
        Assert.AreEqual(NodeKind.End, graph.Nodes.Single(node => node.Id == edge.To).Kind);
    }

    [TestMethod]
    public void HiddenTopLevelRazorReturnDoesNotReconnectUnreachableRendering()
    {
        var page = new RazorSourceFile("@{ return; } @if (Model.Ready) { <p>Later</p> }", Path.GetFullPath("Exit.cshtml"));
        var graph = page.Analyze(-1);
        var guard = graph.Nodes.Single(node => node.Kind == NodeKind.Condition && node.Label == "Model.Ready");
        Assert.IsFalse(guard.IsReachable);
        Assert.DoesNotContain(node => node.Label == "return", graph.Nodes);
        var start = graph.Nodes.Single(node => node.Id == "render_start");
        var end = graph.Nodes.Single(node => node.Id == "render_end");
        Assert.AreEqual(end.Id, graph.Edges.Single(edge => edge.From == start.Id).To);
    }
}
