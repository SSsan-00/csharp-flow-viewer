using Flow.Analysis;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.RenderOracle.Tests;

[TestClass]
public sealed class RazorRenderOracleTests
{
    public TestContext TestContext { get; set; } = null!;

    private const string Candidate = "生成JS（候補）";
    private const string ChangeEvent = "change 発生時（候補）";

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConsecutiveLineOutputUsesRenderedNewlinesWithoutSplittingContinuations(bool show)
    {
        var observed = await RenderOracle.ObserveAsync(TestContext, "LineOutput", Query(show),
            "() => { runLines(); runContinuedLines(); return window.trace.slice(); }");
        CheckTrace(observed.Before, []);
        CheckTrace(observed.After, show
            ? ["def:first", "def:last", "def:after", "def:first", "def:factory", "def:after", "continued"]
            : ["def:after", "def:after"]);
        foreach (var site in new[] { "first", "last", "continued-first", "continued-factory" })
            CheckMarker(observed, site, show ? 1 : 0);

        var page = Parse(observed);
        var graph = Analyze(page, "runLines");
        var output = Next(graph, Condition(page, graph, "Model.ShowActions == true"), "True");
        Assert.AreEqual("生成JS", output.Label);
        var first = Next(graph, output, Candidate);
        var last = Next(graph, first);
        Assert.AreEqual("def:first", VerifyCall(page, first, "first"));
        Assert.AreEqual("def:last", VerifyCall(page, last, "last"));
        Assert.AreEqual("JS断片の終了", Next(graph, last).Label);

        var continued = Analyze(page, "runContinuedLines");
        var uncertain = Next(continued, Condition(page, continued, "true == Model.ShowActions"), "True");
        Assert.AreEqual("生成JS（未確定）", uncertain.Label);
        Assert.IsFalse(continued.Edges.Any(edge => edge.From == uncertain.Id && edge.Label == Candidate));
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task RawValuesInLineOutputExposeCandidatesWithoutCertifyingRuntimeSyntax(bool show, bool ready)
    {
        var observed = await RenderOracle.ObserveAsync(TestContext, "RawLineOutput", Query(show),
            "() => { window.clientReady = " + JsBool(ready) + "; runRaw(); runUnboundedRaw(); return window.trace.slice(); }");
        CheckTrace(observed.Before, []);
        CheckTrace(observed.After, show ? [ready ? "accept:42" : "reject", "raw:exit"] : []);
        foreach (var site in new[] { "raw-accept", "raw-reject", "unbounded" })
            CheckMarker(observed, site, show ? 1 : 0);

        var page = Parse(observed);
        var graph = Analyze(page, "runRaw");
        var output = Next(graph, Condition(page, graph, "Model.ShowActions == true"), "True");
        var client = Next(graph, output, Candidate);
        Assert.AreEqual(Condition(page, graph, "window.clientReady === @Html.Raw(Json.Serialize(true))"), client);
        var accepted = Next(graph, client, "True");
        var rejected = Next(graph, client, "False");
        Assert.AreEqual("accept(@Html.Raw(Json.Serialize(42)))", accepted.Label);
        Assert.AreEqual("reject()", rejected.Label);
        Assert.IsNull(accepted.TargetMethod);
        Assert.IsNull(rejected.TargetMethod);
        Assert.IsTrue(graph.IsPartial);

        var unbounded = Analyze(page, "runUnboundedRaw");
        var unknown = Next(unbounded, Condition(page, unbounded, "true == Model.ShowActions"), "True");
        Assert.AreEqual("生成JS（未確定）", unknown.Label);
        Assert.IsFalse(unbounded.Edges.Any(edge => edge.From == unknown.Id && edge.Label == Candidate));
        Assert.IsTrue(unbounded.IsPartial);
    }

    // サーバー条件 × クライアント条件。未選択のサーバー分岐を
    // 静的グラフから削除することは要求しない（候補グラフだから）。
    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task BranchesAgreeWithRenderedJavaScript(bool show, bool ready)
    {
        var observed = await RenderOracle.ObserveAsync(TestContext, "Branches", Query(show),
            "() => { window.clientReady = " + JsBool(ready) + "; runBranch(); return window.trace.slice(); }");
        // 実レンダリングの成立を確認する独立した fixture の sanity check。
        var name = show ? (ready ? "yes" : "no") : "fallback";
        CheckTrace(observed.Before, []);
        CheckTrace(observed.After, ["def:" + name]);
        CheckMarker(observed, "yes", show ? 1 : 0);
        CheckMarker(observed, "no", show ? 1 : 0);
        CheckMarker(observed, "fallback", show ? 0 : 1);

        var page = Parse(observed);
        var graph = Analyze(page, "runBranch");
        CompareBranch(page, graph, observed, show, ready);

        if (!show || !ready) return;
        // 陰性対照は、同じ正常な実レンダリング結果に対し
        // グラフだけを1種類ずつ改変して比較器に与える。
        var client = Condition(page, graph, "window.clientReady");
        var call = Next(graph, client, "True");
        var server = Condition(page, graph, "Model.ShowActions");
        Reject("client-branches-swapped", "CALL", () => CompareBranch(page, SwapBranches(graph, client), observed, show, ready));
        Reject("server-branches-swapped", "CONDITION", () => CompareBranch(page, SwapBranches(graph, server), observed, show, ready));
        var wrongDefinition = page.Entries.Single(entry => entry.Name == "no");
        Reject("wrong-target-id", "DEFINITION", () => CompareBranch(page,
            ReplaceNode(graph, call with { TargetMethod = wrongDefinition.Id }), observed, show, ready));
        Reject("wrong-offset", "SOURCE", () => CompareBranch(page,
            ReplaceNode(graph, call with { Source = call.Source! with { Offset = call.Source!.Offset + 1 } }),
            observed, show, ready));
        Reject("wrong-line", "SOURCE", () => CompareBranch(page,
            ReplaceNode(graph, call with { Source = call.Source! with { Line = call.Source!.Line + 1 } }),
            observed, show, ready));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(3)]
    public async Task ServerLoopAndSafeAsiAgreeWithActualRepeatCount(int count)
    {
        var observed = await RenderOracle.ObserveAsync(TestContext, "Loops", "?count=" + count,
            "() => { runLoop(); return window.trace.slice(); }");
        CheckTrace(observed.Before, []);
        CheckMarker(observed, "step", count);
        CheckMarker(observed, "finish", count);
        CheckTrace(observed.After, Enumerable.Range(0, count)
            .SelectMany(_ => new[] { "def:step", "def:finish" }).ToArray());
        var page = Parse(observed);
        var graph = Analyze(page, "runLoop");
        CompareLoop(page, graph, observed, count);
        if (count != 3) return;
        var loop = Condition(page, graph, "i < Model.Count");
        var render = Next(graph, loop, "True");
        var exit = Next(graph, loop, "False");
        // 戻り線の消失。実際の HTML には3回分出力されている。
        var bad = graph with { Edges = graph.Edges.Select(e =>
            e.From == render.Id && e.Label is null ? e with { To = exit.Id } : e).ToArray() };
        Reject("missing-loop-back", "LOOP_BACK", () => CompareLoop(page, bad, observed, count));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UnsafeAsiDoesNotInventAnIndependentStatement(bool show)
    {
        var observed = await RenderOracle.ObserveAsync(TestContext, "UnsafeAsi", Query(show),
            "() => { runUnsafe(); return window.trace.slice(); }");
        CheckTrace(observed.Before, []);
        CheckMarker(observed, "factory", show ? 1 : 0);
        // true: factory()(argument()) として実行される。単独の2文ではない。
        CheckTrace(observed.After, show
            ? ["def:factory", "def:argument", "returned:arg"] : ["def:argument"]);
        var page = Parse(observed);
        var graph = Analyze(page, "runUnsafe");
        CompareUnsafeAsi(page, graph, observed);
        if (!show) return;
        var render = Next(graph, Condition(page, graph, "Model.ShowActions"), "True");
        var offset = OffsetOf(page.Text, "/*site:factory*/ factory()") + "/*site:factory*/ ".Length;
        var target = page.Entries.Single(entry => entry.Name == "factory");
        var invented = new FlowNode("render_oracle_mutant", NodeKind.Call, "factory()",
            new SourceRange(offset, "factory()".Length, LineAt(page.Text, offset), page.FilePath),
            target.Id, TargetFilePath: page.FilePath);
        var bad = graph with
        {
            Nodes = graph.Nodes.Append(invented).ToArray(),
            Edges = graph.Edges.Append(new FlowEdge(render.Id, invented.Id, Candidate)).ToArray()
        };
        Reject("unsafe-asi-expanded", "UNSAFE_BOUNDARY", () => CompareUnsafeAsi(page, bad, observed));
    }

    [TestMethod]
    public async Task AClientConditionDoesNotMakeTheTrailingCallASeparateStatement()
    {
        var observed = await RenderOracle.ObserveAsync(TestContext, "UnsafeAsi", "?count=1",
            "() => { window.clientReady = true; runConditionalUnsafe(); return window.trace.slice(); }");
        CheckTrace(observed.Before, []);
        CheckTrace(observed.After, ["prefix", "def:factory", "def:argument", "returned:arg"]);
        CheckMarker(observed, "tail", 1);
        var page = Parse(observed);
        var graph = Analyze(page, "runConditionalUnsafe");
        var render = Next(graph, Condition(page, graph, "Model.Count > 0"), "True");
        var offset = OffsetOf(page.Text, "/*site:tail*/ factory()") + "/*site:tail*/ ".Length;
        var prefix = Condition(page, graph, "window.clientReady");
        Require(Next(graph, render, Candidate).Id == prefix.Id, "CONDITION", "The safe client prefix was lost.");
        var tail = Next(graph, prefix, "False");
        Require(tail.Kind == NodeKind.Exception && graph.IsPartial, "UNSAFE_BOUNDARY",
            $"factory() at offset {offset} has a live continuation.");
        CheckSource(page, tail.Source, "factory()", offset);
    }

    [TestMethod]
    public async Task RebindingMayExecuteTwoDifferentDefinitionsAtTheSameCallSite()
    {
        var original = await RenderOracle.ObserveAsync(TestContext, "Rebind", Query(true),
            "() => { window.swap = false; window.clientReady = true; runRebind(); return window.trace.slice(); }");
        var alternate = await RenderOracle.ObserveAsync(TestContext, "Rebind", Query(true),
            "() => { window.swap = true; window.clientReady = true; runRebind(); return window.trace.slice(); }");
        CheckTrace(original.Before, []);
        CheckTrace(alternate.Before, []);
        CheckTrace(original.After, ["def:target"]);
        CheckTrace(alternate.After, ["def:alternate"]);
        Require(original.Script == alternate.Script && original.Source == alternate.Source,
            "FIXTURE", "同一ソース・同一生成 JS で、クライアント入力だけを変えること");
        CheckMarker(original, "target", 1);
        CheckMarker(alternate, "target", 1);
        var page = Parse(original);
        var graph = Analyze(page, "runRebind");
        CompareRebind(page, graph, original, alternate);
        var call = Next(graph, Condition(page, graph, "window.clientReady"), "True");
        var wrong = page.Entries.Single(entry => entry.Name == "target");
        Reject("rebound-call-pinned", "UNSAFE_LINK", () => CompareRebind(page,
            ReplaceNode(graph, call with { TargetMethod = wrong.Id, TargetFilePath = page.FilePath }),
            original, alternate));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LegacyBindExecutesOnlyAfterTheDomChangeEvent(bool show)
    {
        var observed = await RenderOracle.ObserveAsync(TestContext, "Legacy", Query(show), """
            () => {
                const field = document.querySelector("#field");
                field.value = "b";
                field.dispatchEvent(new Event("change", { bubbles: true }));
                return window.trace.slice();
            }
            """, legacyBind: true);
        CheckTrace(observed.Before, ["def:afterRegistration"]);
        CheckTrace(observed.After, show
            ? ["def:afterRegistration", "def:legacyReload"] : ["def:afterRegistration"]);
        CheckMarker(observed, "registration", show ? 1 : 0);
        Require(observed.Registrations.SequenceEqual(show
            ? ["#field:change:legacyReload", "#native:change"] : ["#native:change"]),
            "RUNTIME_REGISTRATION", $"Observed: {string.Join(",", observed.Registrations)}");
        var page = Parse(observed);
        var graph = Analyze(page, "JavaScript 初期化", prefix: true);
        CompareLegacy(page, graph, observed, show);
        if (!show) return;
        var render = Next(graph, Condition(page, graph, "Model.ShowActions"), "True");
        var registration = Next(graph, render, Candidate);
        var bad = graph with { Edges = graph.Edges.Select(e =>
            e.From == registration.Id && e.Label == ChangeEvent ? e with { Label = null } : e).ToArray() };
        Reject("event-made-synchronous", "EVENT_EDGE", () => CompareLegacy(page, bad, observed, show));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(3)]
    public async Task DynamicSelectorsRemainUncertainWhileActualRowsCallTheSameDefinition(int count)
    {
        var observed = await RenderOracle.ObserveAsync(TestContext, "DynamicBindings", "?count=" + count, """
            () => {
                // Fire in reverse DOM order, including an unbound element and an unrelated event.
                for (const row of [...document.querySelectorAll("button")].reverse()) {
                    for (const type of ["click", "change", "change"]) row.dispatchEvent(new Event(type));
                }
                return window.trace.slice();
            }
            """, legacyBind: true);
        CheckTrace(observed.Before, []);
        var rows = Enumerable.Range(0, count).Select(i => "row_" + i).ToArray();
        CheckTrace(observed.Registrations, rows.Select(id => "#" + id + ":change:reload").ToArray());
        CheckMarker(observed, "registration", count);

        var page = Parse(observed);
        var graph = Analyze(page, "JavaScript 初期化", prefix: true);
        var loop = Condition(page, graph, "i < Model.Count");
        var bind = Next(graph, Next(graph, loop, "True"), Candidate);
        const string expression = """$("#row_@(i)").bind("change", reload)""";
        CheckSource(page, bind.Source, expression, OffsetOf(page.Text, expression));
        var callback = CompareDynamicBinding(graph);
        CheckSource(page, callback.Source, "reload", OffsetOf(page.Text, "reload);"));
        var def = VerifyTarget(page, callback, "reload");
        CheckTrace(observed.After, rows.Reverse().SelectMany(id => new[] { def, id, def, id }).ToArray());

        if (count == 0) return;
        var certaintyMutant = graph with { Edges = graph.Edges.Select(e =>
            e.From == bind.Id && e.To == callback.Id ? e with { Label = ChangeEvent } : e).ToArray() };
        Reject("dynamic-id-marked-static", "SELECTOR_CERTAINTY", () => CompareDynamicBinding(certaintyMutant));

        FlowNode CompareDynamicBinding(FlowDiagram candidate)
        {
            var named = candidate.Edges.Where(e => e.From == bind.Id && e.IsReachable && e.Label is not null).ToArray();
            Require(named.Length == 1 && named[0].Label == "change 発生時（候補・対象要素未確定）",
                "SELECTOR_CERTAINTY", "The receiver varies by render; only the callback definition is known.");
            return One(candidate.Nodes.Where(n => n.Id == named[0].To && n.Kind == NodeKind.Call), "CALL");
        }
    }

    [TestMethod]
    public async Task NativeInlineOnchangeUsesTheActualDomAndOriginalDefinition()
    {
        // bind を生成しないため jQuery の代替は注入しない。native の HTML イベント属性だけを実行。
        var observed = await RenderOracle.ObserveAsync(TestContext, "Legacy", Query(false), """
            () => {
                const field = document.querySelector("#native");
                field.value = "b";
                field.dispatchEvent(new Event("change", { bubbles: true }));
                return window.trace.slice();
            }
            """);
        CheckTrace(observed.Before, ["def:afterRegistration"]);
        CheckTrace(observed.After, ["def:afterRegistration", "def:nativeReload"]);
        Require(observed.Registrations.SequenceEqual(["#native:change"]),
            "RUNTIME_REGISTRATION", "The native DOM handler was not registered.");
        var page = Parse(observed);
        var overview = page.Analyze(-1);
        var eventNode = One(overview.Nodes.Where(n => n.Label == "onchange → nativeReload() · #native"), "REGISTRATION");
        var eventToken = VerifyTarget(page, eventNode, "nativeReload");
        var handler = One(page.Entries.Where(e => page.IsInlineEvent(e.Id)), "ENTRY");
        var graph = page.Analyze(handler.Id);
        var call = One(graph.Nodes.Where(n => n.Kind == NodeKind.Call && n.Label == "nativeReload()"), "CALL");
        const string attribute = "onchange=\"nativeReload()\"";
        CheckSource(page, call.Source, "nativeReload()",
            OffsetOf(page.Text, attribute) + "onchange=\"".Length);
        var callToken = VerifyTarget(page, call, "nativeReload");
        Require(callToken == eventToken, "DEFINITION", "概要図と属性内 JS で定義リンクが異なる");
        CheckTrace(observed.After, observed.Before.Append(callToken).ToArray());
    }

    // 以下の比較器は、RazorSourceFile 以外の製品内部 API や生成コードの
    // 製品パーサーを呼び出さない。観測結果は実 ASP.NET Core + Edge から得る。
    private static void CompareBranch(RazorSourceFile page, FlowDiagram graph,
        Observation observed, bool show, bool ready)
    {
        CheckSeparation(graph);
        var server = Condition(page, graph, "Model.ShowActions");
        Require(Next(graph, Start(graph), "サーバー側の生成").Id == server.Id,
            "SERVER_ENTRY", "サーバー分岐への入口が異なる");
        var render = Next(graph, server, show ? "True" : "False");
        var next = Next(graph, render, Candidate);
        var name = show ? (ready ? "yes" : "no") : "fallback";
        if (show)
        {
            Require(next.Kind == NodeKind.Condition && next.Label == "window.clientReady", "CONDITION",
                "実レンダリングされたクライアント条件に到達しない");
            CheckSource(page, next.Source, "window.clientReady", OffsetOf(page.Text, "window.clientReady"));
            next = Next(graph, next, ready ? "True" : "False");
        }
        var token = VerifyCall(page, next, name);
        CheckTrace(observed.After, [token]);
        Require(Next(graph, next).Label == "JS断片の終了", "CLIENT_EXIT", "分岐後が別の実行経路へ混入");
    }

    private static void CompareLoop(RazorSourceFile page, FlowDiagram graph, Observation observed, int count)
    {
        CheckSeparation(graph);
        var loop = Condition(page, graph, "i < Model.Count");
        Require(Next(graph, Start(graph), "サーバー側の生成").Id == loop.Id, "SERVER_ENTRY", "for の入口");
        var render = Next(graph, loop, "True");
        Require(Next(graph, render).Id == loop.Id, "LOOP_BACK", "描画後に判定へ戻らない");
        Require(Next(graph, loop, "False").Kind == NodeKind.End, "LOOP_EXIT", "for の終了経路");
        // 静的な候補は0回でも残る。実際の反復回数だけ展開して観測と比較する。
        var step = Next(graph, render, Candidate);
        var finish = Next(graph, step);
        var stepToken = VerifyCall(page, step, "step");
        var finishToken = VerifyCall(page, finish, "finish");
        Require(Next(graph, finish).Label == "JS断片の終了", "CLIENT_EXIT", "JS 断片の終端");
        var predicted = new List<string>();
        var current = loop;
        for (var i = 0; i < count; i++)
        {
            var output = Next(graph, current, "True");
            Require(output.Id == render.Id, "LOOP_BODY", "反復中に別の描画へ移動");
            predicted.Add(stepToken);
            predicted.Add(finishToken);
            current = Next(graph, output);
        }
        Require(Next(graph, current, "False").Kind == NodeKind.End, "LOOP_EXIT", "選択経路が終了しない");
        CheckTrace(observed.After, predicted.ToArray());
    }

    private static void CompareUnsafeAsi(RazorSourceFile page, FlowDiagram graph, Observation observed)
    {
        CheckSeparation(graph);
        var render = Next(graph, Condition(page, graph, "Model.ShowActions"), "True");
        Require(!graph.Edges.Any(e => e.From == render.Id && e.Label == Candidate), "UNSAFE_BOUNDARY",
            "実際には後続の (argument()) に接続する出力を独立文として展開した");
        Require(render.Label == "生成JS（未確定）", "UNSAFE_BOUNDARY", "未確定表示がない");
        var offset = OffsetOf(page.Text, "/*site:factory*/ factory()") + "/*site:factory*/ ".Length;
        Require(render.Source is { } range && SamePath(range.FilePath, observed.Path)
            && range.Offset <= offset && range.Offset + range.Length >= offset + "factory()".Length
            && range.Line == LineAt(page.Text, range.Offset), "SOURCE", "未確定出力の原文範囲が不正");
    }

    private static void CompareRebind(RazorSourceFile page, FlowDiagram graph,
        Observation original, Observation alternate)
    {
        CheckSeparation(graph);
        Require(!original.After.SequenceEqual(alternate.After), "FIXTURE", "別定義へ再束縛されていない");
        var render = Next(graph, Condition(page, graph, "Model.ShowActions"), "True");
        var first = Next(graph, render, Candidate);
        var condition = Condition(page, graph, "window.clientReady");
        Require(Reachable(graph, first.Id, condition.Id), "CONDITION", "生成 JS 内で条件に到達しない");
        var call = Next(graph, condition, "True");
        Require(call.Kind == NodeKind.Call && call.Label == "target()", "CALL", "再束縛された呼び出しの欠落");
        CheckCallSource(page, call, "target");
        Require(call.TargetMethod is null && call.TargetFilePath is null && call.TargetDeclaration is null
            && (call.CallTargets?.Count ?? 0) == 0 && (call.ImplementationCandidates?.Count ?? 0) == 0,
            "UNSAFE_LINK", "実際には入力で変わる定義を確定した");
    }

    private static void CompareLegacy(RazorSourceFile page, FlowDiagram graph, Observation observed, bool show)
    {
        CheckSeparation(graph);
        var server = Condition(page, graph, "Model.ShowActions");
        var render = Next(graph, server, "True");
        var registration = Next(graph, render, Candidate);
        const string expression = "$(\"#field\").bind(\"change\", legacyReload)";
        Require(registration.Kind == NodeKind.Call && registration.Label.Contains(".bind(", StringComparison.Ordinal),
            "REGISTRATION", "旧式イベント登録ノードの欠落");
        CheckSource(page, registration.Source, expression,
            OffsetOf(page.Text, "/*site:registration*/ " + expression) + "/*site:registration*/ ".Length);
        var callback = Next(graph, registration, ChangeEvent, "EVENT_EDGE");
        Require(callback.Kind == NodeKind.Call && callback.Label == "legacyReload()", "CALL", "コールバックが異なる");
        // bind の引数は実際の呼び出し式ではなく関数参照。括弧を補って比較しない。
        CheckSource(page, callback.Source, "legacyReload", OffsetOf(page.Text, "legacyReload);"));
        var token = VerifyTarget(page, callback, "legacyReload");
        var continuation = Next(graph, registration, null, "EVENT_EDGE");
        Require(continuation.Label == "JS断片の終了" && continuation.Id != callback.Id
            && !Reachable(graph, continuation.Id, callback.Id, includeEvent: false),
            "EVENT_EDGE", "イベント発火前にコールバックを同期実行する経路がある");
        var selected = Next(graph, server, show ? "True" : "False");
        Require(Reachable(graph, selected.Id, registration.Id) == show,
            "REGISTRATION", "選択されたサーバー経路と登録の有無が矛盾");
        var predicted = show ? observed.Before.Append(token).ToArray() : observed.Before;
        CheckTrace(observed.After, predicted);
    }

    private static RazorSourceFile Parse(Observation observed) => new(observed.Source, observed.Path);

    private static FlowDiagram Analyze(RazorSourceFile page, string name, bool prefix = false)
    {
        var entries = page.Entries.Where(e => prefix ? e.Name.StartsWith(name, StringComparison.Ordinal) : e.Name == name).ToArray();
        Require(entries.Length == 1, "ENTRY", $"解析入口 {name} は一意であること");
        return page.Analyze(entries[0].Id);
    }

    private static FlowNode Start(FlowDiagram graph) => One(graph.Nodes.Where(n => n.Kind == NodeKind.Start), "ENTRY");

    private static FlowNode Condition(RazorSourceFile page, FlowDiagram graph, string expression)
    {
        var node = One(graph.Nodes.Where(n => n.Kind == NodeKind.Condition && n.Label == expression), "CONDITION");
        CheckSource(page, node.Source, expression, OffsetOf(page.Text, expression));
        return node;
    }

    private static FlowNode Next(FlowDiagram graph, FlowNode from, string? label = null, string code = "EDGE")
    {
        var edge = One(graph.Edges.Where(e => e.From == from.Id && e.Label == label && e.IsReachable), code);
        var node = One(graph.Nodes.Where(n => n.Id == edge.To), code);
        Require(node.IsReachable, code, $"到達不能ノード: {node.Label}");
        return node;
    }

    private static T One<T>(IEnumerable<T> candidates, string code)
    {
        var list = candidates.ToArray();
        Require(list.Length == 1, code, $"期待: 1件, 実際: {list.Length}件");
        return list[0];
    }

    private static bool Reachable(FlowDiagram graph, string from, string to, bool includeEvent = true)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        pending.Enqueue(from);
        while (pending.TryDequeue(out var id))
        {
            if (!seen.Add(id)) continue;
            if (id == to) return true;
            foreach (var edge in graph.Edges.Where(e => e.From == id && e.IsReachable
                && (includeEvent || e.Label != ChangeEvent))) pending.Enqueue(edge.To);
        }
        return false;
    }

    private static void CheckSeparation(FlowDiagram graph)
    {
        var start = Start(graph);
        _ = Next(graph, start, "サーバー側の生成");
        _ = Next(graph, start, "ブラウザー側の実行候補");
        // 現行 main の描画ノード ID は render_ から始まる。
        // 共通入口以外でサーバー描画と通常ブラウザー経路を直結してはいけない。
        Require(!graph.Edges.Any(e => e.From != start.Id
            && IsRender(e.From) != IsRender(e.To)), "PHASE", "サーバーとブラウザーを実行順として直結した");
        static bool IsRender(string id) => id.StartsWith("render_", StringComparison.Ordinal);
    }

    private static string VerifyCall(RazorSourceFile page, FlowNode call, string name)
    {
        Require(call.Kind == NodeKind.Call && call.Label == name + "()", "CALL", $"期待した呼び出し: {name}()");
        CheckCallSource(page, call, name);
        return VerifyTarget(page, call, name);
    }

    private static void CheckCallSource(RazorSourceFile page, FlowNode call, string name)
    {
        var marker = "/*site:" + name + "*/ ";
        var expression = name + "()";
        CheckSource(page, call.Source, expression, OffsetOf(page.Text, marker + expression) + marker.Length);
    }

    private static string VerifyTarget(RazorSourceFile page, FlowNode call, string name)
    {
        Require(call.TargetMethod.HasValue && SamePath(call.TargetFilePath, page.FilePath), "DEFINITION",
            "確定リンクがない、またはリンク先ファイルが異なる");
        var entry = One(page.Entries.Where(e => e.Id == call.TargetMethod), "DEFINITION");
        var marker = "/*def:" + name + "*/ ";
        var signature = "function " + name + "(";
        var offset = OffsetOf(page.Text, marker + signature) + marker.Length;
        var navigation = entry.NavigationSource;
        var lineEnd = page.Text.IndexOfAny(['\r', '\n'], offset);
        Require(lineEnd > offset, "FIXTURE", "definition declaration must occupy one source line");
        // 関数名の一致だけでなく、ユーザーがジャンプする元の宣言範囲を検査する。
        Require(entry.Name == name && navigation.Offset == offset && navigation.Line == LineAt(page.Text, offset)
            && SamePath(navigation.FilePath, page.FilePath) && navigation.Length == lineEnd - offset,
            "DEFINITION", $"{name} の宣言位置ではない");
        var declaration = page.Text.Substring(navigation.Offset, navigation.Length);
        Require(declaration.StartsWith(signature, StringComparison.Ordinal)
            && declaration.Contains("window.trace.push(\"def:" + name + "\")", StringComparison.Ordinal),
            "DEFINITION", "リンク先宣言が実行された定義 ID と一致しない");
        return "def:" + entry.Name;
    }

    private static void CheckSource(RazorSourceFile page, SourceRange? range, string text, int offset)
    {
        Require(range is not null && range.Offset == offset && range.Length == text.Length
            && range.Line == LineAt(page.Text, offset) && SamePath(range.FilePath, page.FilePath),
            "SOURCE", $"元ソース位置: {text}, expected offset={offset}, line={LineAt(page.Text, offset)}, actual={range}");
        Require(page.Text.Substring(range!.Offset, range.Length) == text, "SOURCE", "原文が一致しない");
    }

    // 独立した位置の期待値。製品の SourceRange やマッピングを再利用しない。
    private static int OffsetOf(string source, string anchor)
    {
        var first = source.IndexOf(anchor, StringComparison.Ordinal);
        Require(first >= 0 && source.IndexOf(anchor, first + 1, StringComparison.Ordinal) < 0,
            "FIXTURE", $"ソースマーカーが一意でない: {anchor}");
        return first;
    }

    private static int LineAt(string text, int offset) => 1 + text.Take(offset).Count(c => c == '\n');
    private static bool SamePath(string? a, string b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string JsBool(bool value) => value ? "true" : "false";
    private static string Query(bool show) => "?showActions=" + JsBool(show);

    private static void CheckMarker(Observation observed, string name, int count)
    {
        var marker = "/*site:" + name + "*/";
        var actual = observed.Script.Split(marker, StringSplitOptions.None).Length - 1;
        Require(actual == count, "RENDER", $"{marker}: expected={count}, actual={actual}");
    }

    private static void CheckTrace(string[] actual, string[] expected) => Require(actual.SequenceEqual(expected),
        "TRACE", $"expected=[{string.Join(",", expected)}], actual=[{string.Join(",", actual)}]");

    private static FlowDiagram ReplaceNode(FlowDiagram graph, FlowNode replacement) => graph with
    {
        Nodes = graph.Nodes.Select(n => n.Id == replacement.Id ? replacement : n).ToArray()
    };

    private static FlowDiagram SwapBranches(FlowDiagram graph, FlowNode condition) => graph with
    {
        Edges = graph.Edges.Select(e => e.From == condition.Id && e.Label is "True" or "False"
            ? e with { Label = e.Label == "True" ? "False" : "True" } : e).ToArray()
    };

    private static void Require(bool condition, string code, string detail)
    {
        if (!condition) throw new OracleMismatch(code, detail);
    }

    // 単に例外が起きればよいのではなく、意図した比較項目で失敗したか検査する。
    private void Reject(string mutation, string expectedCode, Action compare)
    {
        try { compare(); }
        catch (OracleMismatch failure)
        {
            Assert.AreEqual(expectedCode, failure.Code, failure.Message);
            TestContext.WriteLine($"MUTANT {mutation}: expected={expectedCode}, actual={failure.Code}: {failure.Message}");
            return;
        }
        Assert.Fail($"陰性対照を検出できませんでした: {mutation}, expected={expectedCode}");
    }

    private sealed class OracleMismatch(string code, string detail) : Exception($"{code}: {detail}")
    {
        public string Code { get; } = code;
    }
}
