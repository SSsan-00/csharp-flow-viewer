using System.Collections;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;
using Microsoft.Web.WebView2.Wpf;

internal static class RazorSwitch
{
    internal static async Task RunAsync(string input, string output, bool overview, string? stage = null, string? seeds = null,
        int benchmarkLines = 0, string? commit = null)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const string source = """
            @page
            <button type="button" onclick="firstCheck()">First</button>
            <button type="button" onclick="secondCheck()">Second</button>
            <script>
            function firstCheck() {}
            function secondCheck() {}
            function review() {
                firstCheck();
                secondCheck();
            }
            </script>
            """;
        var rawValues = stage?.StartsWith("razor-raw-values-", StringComparison.Ordinal) == true;
        var mixedValues = stage?.StartsWith("razor-raw-values-mixed-", StringComparison.Ordinal) == true;
        var withRequests = stage?.StartsWith("razor-raw-values-mixed-requests-", StringComparison.Ordinal) == true;
        var legacyLoad = stage?.StartsWith("razor-opaque-legacy-load-", StringComparison.Ordinal) == true;
        var windowOnload = stage?.StartsWith("razor-opaque-window-onload-", StringComparison.Ordinal) == true;
        var onloadCall = stage?.StartsWith("razor-opaque-onload-call-", StringComparison.Ordinal) == true;
        var sourceOnly = stage?.StartsWith("razor-source-only-", StringComparison.Ordinal) == true;
        var sourceOnlyClear = stage == "razor-source-only-clear";
        var sourceOnlyCleared = stage == "razor-source-only-cleared";
        var sourceOnlyChanged = stage == "razor-source-only-changed-source";
        var opaqueMixed = sourceOnly || onloadCall || windowOnload || legacyLoad || stage?.StartsWith("razor-opaque-mixed-", StringComparison.Ordinal) == true;
        var sourceProvenance = stage?.StartsWith("razor-source-provenance-", StringComparison.Ordinal) == true;
        var opaqueOutput = sourceProvenance || opaqueMixed || stage?.StartsWith("razor-opaque-output-", StringComparison.Ordinal) == true;
        var comparisonValue = mixedValues ? "@Model.Value" : "@Html.Raw(Model.Value)";
        var unresolvedSave = stage == "razor-unresolved-model-save" || (rawValues || opaqueOutput) && stage!.EndsWith("-save", StringComparison.Ordinal);
        var unresolvedReopen = sourceOnlyClear || sourceOnlyCleared || sourceOnlyChanged
            || stage == "razor-unresolved-model-reopen" || (rawValues || opaqueOutput) && stage!.EndsWith("-reopen", StringComparison.Ordinal);
        var unresolvedHeld = stage == "razor-unresolved-model-changed" || (rawValues || opaqueOutput) && stage!.EndsWith("-changed", StringComparison.Ordinal);
        var callReturn = stage == "razor-call-return";
        var bench = benchmarkLines != 0;
        var benchHeld = bench && stage!.Contains("-held-", StringComparison.Ordinal);
        var benchRestored = bench && stage!.Contains("-restored-", StringComparison.Ordinal);
        var native = stage == "razor-durable-native";
        var boundary = stage == "razor-durable-many-records";
        var downgrade = stage == "razor-durable-downgrade";
        var reupgrade = stage == "razor-durable-reupgrade";
        var clear = stage == "razor-durable-clear";
        var cleared = stage == "razor-durable-cleared-reopen";
        var conflict = stage == "razor-durable-write-conflict";
        var tombstone = stage == "razor-durable-clear-tombstone";
        var importProof = stage == "razor-durable-import-proof";
        var publicationRace = stage == "razor-durable-publication-race";
        var crashAttempt = stage == "razor-durable-crash-attempt";
        var crashReopen = stage == "razor-durable-crash-reopen";
        var raceReopen = stage == "razor-durable-race-reopen";
        var rebuilt = stage == "razor-durable-rebuild-hold";
        var reopen = stage is "razor-durable-reopen" or "razor-durable-no-proof" || downgrade || reupgrade
            || unresolvedReopen || unresolvedHeld || clear || cleared || conflict || native || tombstone || rebuilt || importProof || publicationRace || raceReopen || crashAttempt || crashReopen || benchHeld || benchRestored;
        var fixture = reupgrade || cleared || tombstone || raceReopen || crashReopen || sourceOnlyCleared ? File.ReadAllText(Path.Combine(seeds!, "fixture-root.txt"))
            : Path.Combine(reopen ? seeds! : output, "fixture");
        if (reopen)
        {
            var origin = bench ? Path.Combine(seeds!, "observed-v2") : Path.Combine(seeds!, "profile", "file-states", "v2");
            var target = Path.Combine(output, "profile", "file-states", "v2");
            ClearRestart.CopyV2(origin, target);
            if (unresolvedReopen || unresolvedHeld)
            {
                File.Copy(Path.Combine(seeds!, "profile", "last-project.json"),
                    Path.Combine(output, "profile", "last-project.json"));
                if (sourceOnlyChanged)
                    File.AppendAllText(Path.Combine(fixture, "A.cshtml"), "\n<p>Source changed.</p>");
                if (unresolvedHeld)
                {
                    if (opaqueOutput)
                    {
                        var generator = Path.Combine(fixture, "A.cshtml.cs");
                        File.WriteAllText(generator, File.ReadAllText(generator)
                            .Replace("if (isReady) secondCheck();", "if (!isReady) secondCheck();", StringComparison.Ordinal));
                    }
                    else File.AppendAllText(Path.Combine(fixture, "A.cshtml"), "\n<p>Unchanged offsets; changed input.</p>");
                }
            }
            if (tombstone)
            {
                // Deliberately oppose valid earlier roots/proof to newer explicit-clear
                // records for the same source. This is not how import normally writes.
                var file = Directory.GetFiles(target, "*.json").Single();
                var newer = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
                var earlier = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(seeds!, "before-clear-v2.json")))!.AsObject();
                if (newer["Revision"]!.GetValue<long>() <= earlier["Revision"]!.GetValue<long>()
                    || newer["EditedTargets"]!.AsArray().Count <= earlier["EditedTargets"]!.AsArray().Count
                    || earlier["RazorEdits"]!.AsObject().Count != 1)
                    throw new InvalidDataException("Invalid competing proof and clear fixture.");
                foreach (var field in new[] { "Diagrams", "RazorEdits", "ActiveDiagram" })
                    newer[field] = earlier[field]?.DeepClone();
                File.WriteAllText(file, newer.ToJsonString());
            }
            if (stage == "razor-durable-no-proof")
            {
                foreach (var path in Directory.GetFiles(target, "*.json"))
                {
                    var state = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                    state.Remove("RazorEdits");
                    state.Remove("SourceMarks"); // Simulate a saved file from before source marks.
                    File.WriteAllText(path, state.ToJsonString());
                }
            }
        }
        else
        {
            Directory.CreateDirectory(fixture);
            File.Copy(Path.Combine(input, "Synthetic.csproj"), Path.Combine(fixture, "Synthetic.csproj"));
            File.Copy(Path.Combine(input, "NuGet.Config"), Path.Combine(fixture, "NuGet.Config"));
            File.Copy(Path.Combine(input, "global.json"), Path.Combine(fixture, "global.json"));
            if (bench)
            {
                // Scale HTML input without adding registrations or Razor render constructs.
                var start = source.TrimEnd().Replace("\r\n", "\n") + "\n";
                var count = start.Count(c => c == '\n');
                var authored = start + string.Concat(Enumerable.Range(1, benchmarkLines - count)
                    .Select(i => $"<p>Review fixture row {i:D5}</p>\n"));
                File.WriteAllText(Path.Combine(fixture, "A.cshtml"), authored);
                File.WriteAllText(Path.Combine(fixture, "B.cshtml"), source);
            }
            else
            {
                File.WriteAllText(Path.Combine(fixture, "A.cshtml"), callReturn
                    ? source.Replace("@page", "@page\n@model MissingPageModel\n<script src=\"/external.js\"></script>\n<script src=\"/missing.js\"></script>")
                        .Replace("function firstCheck() {}", "")
                    : rawValues ? source.Replace("@page", "@page\n@model Fixture.UnavailableModel")
                        .Replace("function review() {", $$"""
                            function review() {
                            @if (Model.Enabled) {
                            @:if (status === "{{comparisonValue}}") {
                            @:    handle(@Html.Raw(Json.Serialize(Model.Number)));
                            @:}
                            }
                            """, StringComparison.Ordinal)
                    : unresolvedSave ? source.Replace("@page", "@page\n@model Fixture.UnavailableModel")
                        .Replace("<button", "@if (Model.Enabled) {\n<button", StringComparison.Ordinal)
                        .Replace("</button>", "</button>\n}", StringComparison.Ordinal) : source);
                if (callReturn)
                {
                    Directory.CreateDirectory(Path.Combine(fixture, "wwwroot"));
                    File.WriteAllText(Path.Combine(fixture, "wwwroot", "external.js"), "function firstCheck() {}");
                }
                File.WriteAllText(Path.Combine(fixture, "B.cshtml"), source);
            }
            if (opaqueOutput)
            {
                File.WriteAllText(Path.Combine(fixture, "A.cshtml.cs"), """
                    using System.Text;
                    namespace Fixture;
                    public sealed class DynamicPage : Microsoft.AspNetCore.Mvc.RazorPages.PageModel
                    {
                        public string Status { get; } = "initial";
                        public bool Enabled { get; } = true;
                        public string BuildScript(string status)
                        {
                            var builder = new StringBuilder("firstCheck();");
                            if (status == "initial")
                                builder.Append("if (isReady) secondCheck();");
                            return builder.ToString();
                        }
                    }
                    """);
                File.WriteAllText(Path.Combine(fixture, "A.cshtml"), source
                    .Replace("@page", "@page\n@model Fixture.DynamicPage", StringComparison.Ordinal)
                    .Replace("function review() {", """
                        function review() {
                        @if (Model.Enabled) {
                        @:@Html.Raw(Model.BuildScript(Model.Status))
                        }
                        """, StringComparison.Ordinal));
                if (sourceProvenance)
                {
                    var path = Path.Combine(fixture, "A.cshtml");
                    var razor = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal).Replace(
                        "@:@Html.Raw(Model.BuildScript(Model.Status))\n}",
                        "@:@Html.Raw(Model.BuildScript(Model.Status))\n} else {\n@:if (ready) {\n@:    draw();\n@:}\n}",
                        StringComparison.Ordinal);
                    File.WriteAllText(path, razor + "\n<script>window.onload = unknownHandler(runtimeFlag);</script>\n");
                }
                if (opaqueMixed)
                {
                    var path = Path.Combine(fixture, "A.cshtml");
                    File.WriteAllText(path, File.ReadAllText(path).Replace(
                        "@:@Html.Raw(Model.BuildScript(Model.Status))",
                        sourceOnly ? "@:@Html.Raw(Model.BuildScript(Model.Status));\n@:@Html.Raw(Model.BuildScript(Model.Status));"
                            : "@:@(Html.Raw(Model.BuildScript(Model.Status)));\n@:afterRender();",
                        StringComparison.Ordinal));
                    if (legacyLoad)
                        File.AppendAllText(path, "\n<script>window.attachEvent('onLOAD', secondCheck);</script>\n");
                    if (windowOnload)
                        File.AppendAllText(path, "\n<script>window.onload = secondCheck;</script>\n");
                    if (onloadCall)
                        File.AppendAllText(path, """

                            <script>
                            function createLoadHandler(chooseFirst) {
                                return chooseFirst ? firstCheck : secondCheck;
                            }
                            window.onload = createLoadHandler(window.routeFlag);
                            </script>
                            """);
                }
            }
            if (rawValues && !overview)
            {
                var file = Path.Combine(fixture, "A.cshtml");
                File.WriteAllText(file, File.ReadAllText(file).Replace("</script>", """
                    function sibling() {
                    @if (Model.Enabled) {
                    @:if (status === "@Html.Raw(Model.Other)") {
                    @:    handle(@Html.Raw(Json.Serialize(Model.Other)));
                    @:}
                    }
                    }
                    </script>
                    """, StringComparison.Ordinal));
            }
            if (withRequests)
                File.AppendAllText(Path.Combine(fixture, "A.cshtml"), """

                    <form method="post"></form>
                    <script>
                    function sendRequest() {
                        var xhr = new XMLHttpRequest();
                        xhr.open("POST", "?handler=Save", true);
                        xhr.send();
                    }
                    </script>
                    """);
            if (boundary)
            {
                var declarations = Enumerable.Range(1, 2047).Select(i =>
                    $"function fill{i}() {{ firstCheck(); }}");
                File.WriteAllText(Path.Combine(fixture, "Fill.cshtml"),
                    source.Replace("</script>", string.Join("\n", declarations) + "\n</script>"));
            }
        }
        var type = typeof(MainWindow);
        var window = new MainWindow();
        var autoReopen = unresolvedReopen || unresolvedHeld;
        var useWebView = native || callReturn || unresolvedSave || autoReopen;
        foreach (var startup in autoReopen ? Array.Empty<string>()
            : useWebView ? new[] { "RestoreProject" } : new[] { "StartPreview", "RestoreProject" })
            window.Loaded -= (RoutedEventHandler)type.GetMethod(startup, members)!.CreateDelegate(typeof(RoutedEventHandler), window);
        if (!useWebView) type.GetField("previewUnavailable", members)!.SetValue(window, true);
        window.Show();
        try
        {
            if (!autoReopen)
                await (Task)Call("ChangeProjectAsync", Path.Combine(fixture, "Synthetic.csproj"),
                    new ProjectOptions("Release", "net9.0"), null, false, false)!;

            var start = bench ? Stopwatch.GetTimestamp() : 0;
            var openAllocated = bench ? GC.GetTotalAllocatedBytes(true) : 0;
            if (autoReopen)
                await Program.Wait(() => !Field<bool>("busy") && !Field<bool>("restoringProjectSearch")
                    && Field<ProjectFile?>("currentFile")?.Path == Path.Combine(fixture, "A.cshtml")
                    && Field<FlowDiagram?>("diagram") is not null && !ReviewUpdating(), "real startup Razor review");
            else await Open("A.cshtml");
            var graph = Field<FlowDiagram>("diagram");
            if (rawValues) Check(overview ? Field<MethodEntry>("method").Id == -1 : Field<MethodEntry>("method").Name == "review",
                "startup reopens the intended Razor function or overview");
            if (opaqueOutput)
            {
                const string role = "razor-authored-opaque-output";
                Check(Field<MethodEntry>("method").Name == "review", "startup opens the authored function");
                Check(graph.IncompleteAnnotationEvidence, "StringBuilder JS has no certified client instructions");
                if (legacyLoad)
                {
                    Check(graph.Notices.Any(n => n.Contains("LOADの旧式イベント登録", StringComparison.Ordinal))
                        && graph.Notices.Any(n => n.Contains("イベント対象の要素を静的", StringComparison.Ordinal)),
                        "retains both lifecycle diagnostics without treating the browser as verified");
                }
                if (windowOnload)
                    Check(graph.Notices.Any(n => n.Contains("イベント対象の要素を静的", StringComparison.Ordinal))
                        && !graph.Notices.Any(n => n.Contains("旧式イベント登録", StringComparison.Ordinal)),
                        "onload assignment remains a browser candidate and is not a legacy registration");
                if (onloadCall)
                    Check(graph.Notices.Any(n => n.Contains("loadの関数を一意に特定できません", StringComparison.Ordinal)),
                        "initialization call is not treated as the load callback");
                // SyntaxRole already exists on the historical probe model.
                var mark = graph.Nodes.Single(node => opaqueMixed
                    ? node.Label == "生成JS（未確定）" && node.SyntaxRole is null
                    : node.SyntaxRole == role);
                if (sourceOnly)
                {
                    if (unresolvedSave)
                    {
                        Edit(mark.Id, "mark");
                        await Open("B.cshtml");
                        Check(Roots().Marked.Count == 0 && Paint().Length == 0, "another file cannot receive a source mark");
                        await Open("A.cshtml");
                    }
                    var expectedSource = !sourceOnlyCleared && !sourceOnlyChanged;
                    Check(Roots().Marked.Count == 0 && HasColor(mark.Source!, true) == expectedSource,
                        "unreplayable diagram mark remains visible at the exact source range only");
                    await Program.Wait(() => Field<bool>("rendered"), "source-only fixture rendered");
                    var sourceBrowser = Field<WebView2CompositionControl>("Web").CoreWebView2;
                    var querySourceOnly = $$"""
                        [...document.querySelectorAll('#graph [data-flow-id]')]
                            .find(node => node.dataset.flowId === {{JsonSerializer.Serialize(mark.Id)}})
                            ?.classList.contains('marked')
                        """;
                    var markedSvg = await sourceBrowser.ExecuteScriptAsync(querySourceOnly);
                    Check(markedSvg == "false", "unknown browser block is not colored by a source-only record: " + markedSvg);
                    if (sourceOnlyClear)
                    {
                        var key = (string)type.GetProperty("AnnotationKey", members)!.GetValue(window)!;
                        Check(Call("ClearConfirmedAnnotations", key, false) is true,
                            "clear all reaches source marks even with no diagram roots");
                        Check(!HasColor(mark.Source!, true), "clear immediately removes the source highlight");
                        File.WriteAllText(Path.Combine(output, "fixture-root.txt"), fixture);
                    }
                    Console.WriteLine($"PASS Razor {stage}, PID {Environment.ProcessId}.");
                    return;
                }
                var condition = graph.Nodes.Single(node => node.Kind == NodeKind.Condition
                    && node.SyntaxRole == "if" && node.GeneratedFrom is null && node.Label == "Model.Enabled");
                var other = graph.Nodes.Single(node => node.Label == "firstCheck()");
                FlowNode[] authoredJs = sourceProvenance
                    ? [graph.Nodes.Single(node => node.GeneratedFrom is not null && node.Kind == NodeKind.Condition),
                        graph.Nodes.Single(node => node.GeneratedFrom is not null && node.Label == "draw()")]
                    : [];
                Check(Call("ActiveRazorProofReason") as string == "razor-authored-opaque-output-mark-v1",
                    "the exact source site can record an explicit mark");
                if (sourceProvenance && unresolvedSave)
                    await CheckOverlappingPreviewRenders();
                if (unresolvedSave)
                {
                    Edit(condition.Id, "mark");
                    await Open("B.cshtml");
                    Check(Roots().Marked.Count == 0 && Paint().Length == 0, "Razor B never receives A's mark");
                    await Open("A.cshtml");
                    Check(Roots().Marked.SetEquals([condition.Id]) && HasColor(condition.Source!, true)
                        && !HasColor(mark.Source!, true),
                        "authored Razor condition alone survives A→B→A without marking generated output");
                    Edit(condition.Id, "clear");
                    await Open("B.cshtml");
                    await Open("A.cshtml");
                    Check(Roots().Marked.Count == 0 && !HasColor(condition.Source!, true),
                        "a cleared Razor condition stays cleared after another file round trip");
                    if (sourceProvenance)
                    {
                        var generatedCall = authoredJs[^1];
                        Edit(generatedCall.Id, "mark");
                        await Open("B.cshtml");
                        await Open("A.cshtml");
                        Check(Roots().Marked.SetEquals([generatedCall.Id]) && HasColor(generatedCall.Source!, true)
                            && !HasColor(mark.Source!, true), "literal JS mark alone survives a file round trip");
                        Edit(generatedCall.Id, "clear");
                        await Open("B.cshtml");
                        await Open("A.cshtml");
                        Check(Roots().Marked.Count == 0 && !HasColor(generatedCall.Source!, true),
                            "cleared literal JS mark stays cleared");
                    }
                    if (opaqueMixed)
                    {
                        Edit(mark.Id, "mark");
                        await Open("B.cshtml");
                        Check(Roots().Marked.Count == 0 && Paint().Length == 0, "Razor B never receives the opaque block mark");
                        await Open("A.cshtml");
                        Check(Roots().Marked.SetEquals([mark.Id]) && HasColor(mark.Source!, true),
                            "the visible source block mark must survive A-B-A even though emitted JS is unknown");
                        Edit(mark.Id, "clear");
                        await Open("B.cshtml");
                        await Open("A.cshtml");
                        Check(Roots().Marked.Count == 0 && !HasColor(mark.Source!, true),
                            "the cleared opaque block mark must not reappear after a file round trip");
                    }
                    Edit(condition.Id, "mark");
                    Edit(mark.Id, "mark");
                    foreach (var candidate in authoredJs) Edit(candidate.Id, "mark");
                    if (sourceProvenance)
                        await CheckFileAndMethodPresentation(condition.Id);
                    Edit(other.Id, "mark");
                }
                var expected = !unresolvedHeld;
                var expectedJs = expected ? authoredJs.Select(node => node.Id).ToArray() : Array.Empty<string>();
                string[] expectedMarks = unresolvedSave ? [condition.Id, mark.Id, other.Id, .. expectedJs]
                    : !expected ? [] : [condition.Id, mark.Id, .. expectedJs];
                Check(Roots().Marked.SetEquals(expectedMarks) && Roots().GrayRoots.Count == 0,
                    "exact authored marks recover; no browser call or gray is replayed");
                var expectOutputMark = expected;
                // This stage changes the C# generator, not the Razor document: only the
                // graph marks lose their proof. Explicit marks remain on the exact source.
                var expectSourceMark = expected || unresolvedHeld;
                await Program.Wait(() => HasColor(mark.Source!, true) == expectSourceMark
                    && HasColor(condition.Source!, true) == expectSourceMark
                    && authoredJs.All(node => HasColor(node.Source!, true) == expectSourceMark)
                    && Field<bool>("rendered") && !ReviewUpdating(),
                    "authored Razor source colors and SVG ready");
                var browser = Field<WebView2CompositionControl>("Web").CoreWebView2;
                var query = $$"""
                    (() => {
                        const nodes = [...document.querySelectorAll('#graph [data-flow-id]')];
                        return {{JsonSerializer.Serialize(new[] { new { id = mark.Id, expected = expectOutputMark },
                            new { id = condition.Id, expected } }.Concat(authoredJs.Select(node => new { id = node.Id, expected })))}}.every(({ id, expected }) => {
                            const node = nodes.find(n => n.dataset.flowId === id);
                            return !!node && node.classList.contains('marked') === expected;
                        });
                    })()
                    """;
                var timeout = DateTime.UtcNow.AddSeconds(15);
                while (await browser.ExecuteScriptAsync(query).WaitAsync(TimeSpan.FromSeconds(5)) != "true")
                {
                    Check(DateTime.UtcNow < timeout, "WebView2 agrees with the exact authored marks");
                    await Task.Delay(25);
                }
                Console.WriteLine($"PASS Razor {stage}, PID {Environment.ProcessId}.");
                return;
            }
            Check(callReturn || graph.IsPartial == (overview || rawValues) && graph.IncompleteAnnotationEvidence == rawValues &&
                graph.Notices.Any(n => n.Contains("@model", StringComparison.Ordinal)), "expected Razor view and PageModel diagnostic");
            var first = graph.Nodes.Single(n => n.Label == (rawValues
                ? $$"""status === "{{comparisonValue}}" """
                    .TrimEnd()
                : overview ? "onclick → firstCheck()" : "firstCheck()"));
            var second = graph.Nodes.Single(n => n.Label == (rawValues
                ? "handle(@Html.Raw(Json.Serialize(Model.Number)))"
                : overview ? "onclick → secondCheck()" : "secondCheck()"));
            if (unresolvedSave || autoReopen)
            {
                var page = Field<RazorSourceFile>("razorSource");
                Check(page.ModelName == "Fixture.UnavailableModel" && page.AnnotationInput?.Complete == false,
                    "named PageModel is missing; remaining inputs were read");
                if (withRequests)
                    Check((Call("ActiveRazorProofReason") as string)
                        == "razor-authored-js-raw-value-independent-request-v1",
                        "only the selected function has exact evidence for this page with requests");
                if (unresolvedSave)
                {
                    Edit(first.Id, "mark");
                    Edit(second.Id, "gray");
                }
                var expected = !unresolvedHeld;
                var roots = Roots();
                Check(roots.Marked.SetEquals(expected ? [first.Id] : []) && roots.GrayRoots.SetEquals(expected ? [second.Id] : []),
                    expected ? "real startup must restore the unchanged Razor annotation roots"
                        : "changed Razor source must not restore before verification");
                await Program.Wait(() => HasColor(first.Source!, true) == expected && HasColor(second.Source!, false) == expected
                    && Field<bool>("rendered") && !ReviewUpdating(), "AvalonEdit marks and SVG ready");
                var web = Field<WebView2CompositionControl>("Web").CoreWebView2;
                var script = $$"""
                    (() => {
                        const nodes = [...document.querySelectorAll('#graph [data-flow-id]')];
                        const mark = nodes.find(n => n.dataset.flowId === {{JsonSerializer.Serialize(first.Id)}});
                        const gray = nodes.find(n => n.dataset.flowId === {{JsonSerializer.Serialize(second.Id)}});
                        return mark?.classList.contains('marked') === {{JsonSerializer.Serialize(expected)}}
                            && gray?.classList.contains('grayed') === {{JsonSerializer.Serialize(expected)}};
                    })()
                    """;
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (await web.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(5)) != "true")
                {
                    Check(DateTime.UtcNow < deadline, "native WebView2 colors agree with the exact Razor roots");
                    await Task.Delay(25);
                }
                Console.WriteLine($"PASS Razor {stage}, PID {Environment.ProcessId}.");
                return;
            }
            if (callReturn)
            {
                var caller = Field<MethodEntry>("method");
                var sourceFile = Field<ProjectFile>("currentFile");
                var target = first.TargetFilePath;
                var page = Field<RazorSourceFile>("razorSource");
                Check(page.AnnotationInput?.Complete == false && !page.CanRestoreExactLocalAnnotation(caller.Id)
                    && Call("ActiveRazorProofReason") is null, "caller is not eligible for exact disk restoration");
                var store = new AnnotationStateStore(Field<string>("fileStatePath"));
                Check(target?.EndsWith("external.js", StringComparison.Ordinal) == true && first.TargetMethod is not null,
                    "partial Razor still resolves the external call");
                Edit(first.Id, "mark");
                Edit(second.Id, "gray");
                await Program.Wait(() => HasColor(first.Source!, true) && HasColor(second.Source!, false) && !ReviewUpdating(),
                    "initial mark and gray");
                var initialPaint = Paint();
                var initialCounts = Counts();
                for (int trip = 0; trip < 3; trip++)
                {
                    Call("SelectNode", first, true);
                    await (Task)Call("FollowSelectedAsync")!;
                    Check(Field<ProjectFile>("currentFile").Path == target && Roots().Marked.Count == 0 && Roots().GrayRoots.Count == 0,
                        "F12 reached a distinct file without transferring the caller's roots");
                    if (trip == 2)
                    {
                        // An independent writer changes the committed caller roots while it is away.
                        var saved = store.Read()!;
                        var record = saved.ActiveDiagram!;
                        saved.Diagrams[record] = saved.Diagrams[record] with { GrayRoots = [] };
                        store.Commit(saved);
                    }
                    await (Task)Call("FindOrReturnToCallerAsync")!;
                    Check(Field<ProjectFile>("currentFile") == sourceFile && Field<MethodEntry>("method") == caller
                        && Field<FlowNode>("selectedNode").Id == first.Id, "Back restores the exact caller and call selection");
                    await Program.Wait(() => !ReviewUpdating(), "caller review after return");
                    Check(Roots().Marked.SetEquals(trip == 0 ? [first.Id] : [])
                        && Roots().GrayRoots.SetEquals(trip < 2 ? [second.Id] : []),
                        "Back keeps live roots, honors committed changes and never resurrects a clear");
                    await Program.Wait(() => trip == 0 ? Paint().SequenceEqual(initialPaint) && Counts() == initialCounts
                        : !HasColor(first.Source!, true) && HasColor(second.Source!, false) == (trip == 1), "caller colors and review counts");
                    await VerifyCallPreview(trip == 0, trip < 2);
                    if (trip == 0) Edit(first.Id, "clear");
                }
                Console.WriteLine("PASS Razor F12 and Back: caller selection, WPF ranges/counts, native WebView2 marks, and no stale clear.");
                return;

                async Task VerifyCallPreview(bool marked, bool grayed)
                {
                    var script = $$"""
                        (() => {
                            const nodes = [...document.querySelectorAll('#graph [data-flow-id]')];
                            const first = nodes.find(n => n.dataset.flowId === {{JsonSerializer.Serialize(first.Id)}});
                            const second = nodes.find(n => n.dataset.flowId === {{JsonSerializer.Serialize(second.Id)}});
                            return first?.classList.contains('selected') === true
                                && first.classList.contains('marked') === {{JsonSerializer.Serialize(marked)}}
                                && second?.classList.contains('grayed') === {{JsonSerializer.Serialize(grayed)}};
                        })()
                        """;
                    var timer = Stopwatch.StartNew();
                    while (timer.Elapsed < TimeSpan.FromSeconds(30))
                    {
                        if (Field<bool>("rendered") && Field<WebView2CompositionControl>("Web").CoreWebView2 is { } web
                            && await web.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(5)) == "true")
                            return;
                        await Task.Delay(35);
                    }
                    throw new InvalidDataException("The returned SVG did not restore the caller selection and expected annotations.");
                }
            }
            if (bench)
            {
                var file = Path.Combine(fixture, "A.cshtml");
                var fileHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
                Check(File.ReadLines(file).Count() == benchmarkLines, "exact fixture line count");
                var product = type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
                Check(product.EndsWith(commit!, StringComparison.OrdinalIgnoreCase), "probe loaded the expected product commit");
                var stateFile = new AnnotationStateStore(Field<string>("fileStatePath")).StatePath;
                var proofBytes = 0L;
                var writtenBytes = 0L;
                var clearedBytes = 0L;
                double? markMs = null;
                double? clearMs = null;
                long? markAllocated = null;
                long? clearAllocated = null;

                bool Active() => Roots().Marked.SetEquals([first.Id]) && Roots().GrayRoots.SetEquals([second.Id])
                    && HasColor(first.Source!, true) && HasColor(second.Source!, false);
                bool Held() => Roots().Marked.Count == 0 && Roots().GrayRoots.Count == 0 && Paint().Length == 0;
                if (reopen) Check(benchHeld ? Held() : Active(), "same persisted input has the expected held or restored outcome");
                var reviewCounts = Counts();
                var openMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                openAllocated = GC.GetTotalAllocatedBytes(true) - openAllocated;

                if (!reopen)
                {
                    var markStart = Stopwatch.GetTimestamp();
                    var allocated = GC.GetTotalAllocatedBytes(true);
                    Edit(first.Id, "mark");
                    Edit(second.Id, "gray");
                    await Program.Wait(() => Active() && !ReviewUpdating(), "partial overview mark and gray painted");
                    markMs = Stopwatch.GetElapsedTime(markStart).TotalMilliseconds;
                    markAllocated = GC.GetTotalAllocatedBytes(true) - allocated;
                }
                Check(File.Exists(stateFile), "committed partial annotation exists on disk");
                writtenBytes = new FileInfo(stateFile).Length;
                using (var observed = JsonDocument.Parse(File.ReadAllBytes(stateFile)))
                {
                    var state = observed.RootElement;
                    Check(state.GetProperty("Diagrams").EnumerateObject().Count(row =>
                        row.Value.GetProperty("Partial").GetBoolean() &&
                        row.Value.GetProperty("Marked").EnumerateArray().Select(x => x.GetString()).SequenceEqual([first.Id]) &&
                        row.Value.GetProperty("GrayRoots").EnumerateArray().Select(x => x.GetString()).SequenceEqual([second.Id])) == 1,
                        "stored roots belong to the measured partial diagram");
                    if (state.TryGetProperty("RazorEdits", out var receipts))
                        proofBytes = System.Text.Encoding.UTF8.GetByteCount(receipts.GetRawText());
                    if (reopen)
                        Check(benchRestored == (proofBytes > 2), "reopened from the expected proof-bearing or legacy writer");
                }
                if (!reopen)
                    ClearRestart.CopyV2(Path.GetDirectoryName(stateFile)!, Path.Combine(output, "observed-v2"));

                var warm = new List<double>();
                var warmAllocated = new List<long>();
                for (var i = 0; i < 3; i++)
                {
                    var warmStart = Stopwatch.GetTimestamp();
                    var allocated = GC.GetTotalAllocatedBytes(true);
                    await Open("B.cshtml");
                    Check(Held(), "warm navigation must not color the other file");
                    await Open("A.cshtml");
                    Check(benchHeld ? Held() : Active(), "warm navigation retains expected state");
                    warm.Add(Stopwatch.GetElapsedTime(warmStart).TotalMilliseconds);
                    warmAllocated.Add(GC.GetTotalAllocatedBytes(true) - allocated);
                }
                if (!reopen)
                {
                    var store = new AnnotationStateStore(Field<string>("fileStatePath"));
                    var priorRevision = store.Read()!.Revision;
                    var clearStart = Stopwatch.GetTimestamp();
                    var allocated = GC.GetTotalAllocatedBytes(true);
                    Edit(first.Id, "clear");
                    Edit(second.Id, "clear");
                    await Program.Wait(() => Held() && !ReviewUpdating(), "partial overview clear painted");
                    clearMs = Stopwatch.GetElapsedTime(clearStart).TotalMilliseconds;
                    clearAllocated = GC.GetTotalAllocatedBytes(true) - allocated;
                    Check(store.Read()!.Revision == priorRevision + 2, "both clears committed");
                    clearedBytes = new FileInfo(stateFile).Length;
                }
                Console.WriteLine(JsonSerializer.Serialize(new {
                    stage, lines = benchmarkLines, fileHash, product, pid = Environment.ProcessId,
                    fileCoverage = reviewCounts.Source, diagramCoverage = reviewCounts.Diagram,
                    rootWitness = new[] { first, second }.Select(n => new {
                        n.Id, n.Label, n.Source!.Offset, n.Source.Length, n.Source.Line,
                        file = n.Source.FilePath is { } sourcePath ? Path.GetRelativePath(fixture, sourcePath) : null
                    }).ToArray(),
                    openMs, openAllocated, markAndGrayMs = markMs, markAllocated, clearMs, clearAllocated,
                    warmMs = warm, warmAllocated, writtenBytes, clearedBytes, proofBytes,
                    managedHeap = GC.GetTotalMemory(forceFullCollection: true)
                }));
                return;
            }
            if (reopen)
            {
                var roots = Roots();
                if (raceReopen)
                {
                    Check(roots.Marked.Count == 0 && roots.GrayRoots.SetEquals([first.Id, second.Id])
                        && !HasColor(first.Source!, true) && HasColor(first.Source!, false),
                        "independent restart preserves the newer mark-to-gray edit");
                    Console.WriteLine($"PASS Razor {stage}, PID {Environment.ProcessId}.");
                    return;
                }
                if (crashReopen)
                {
                    Check(roots.Marked.SetEquals([first.Id]) && roots.GrayRoots.SetEquals([second.Id])
                        && HasColor(first.Source!, true) && HasColor(second.Source!, false),
                        "restart after killed writer retains original proof and roots");
                    Console.WriteLine($"PASS Razor {stage}, PID {Environment.ProcessId}.");
                    return;
                }
                if (crashAttempt)
                {
                    Check(roots.Marked.SetEquals([first.Id]) && roots.GrayRoots.SetEquals([second.Id]),
                        "the writer opened the authentic earlier proof before attempting the new edit");
                    var store = new AnnotationStateStore(Field<string>("fileStatePath"));
                    File.Copy(store.StatePath, Path.Combine(output, "before-shutdown.json"));
                    File.WriteAllText(Path.Combine(output, "fixture-root.txt"), fixture);
                    Environment.SetEnvironmentVariable("FLOW_PROBE_COMMIT_CHECKPOINT", Path.Combine(output, "checkpoint.ready"));
                    try { Edit(first.Id, "gray"); }
                    finally { Environment.SetEnvironmentVariable("FLOW_PROBE_COMMIT_CHECKPOINT", null); }
                    throw new InvalidDataException("The test controller did not terminate the paused writer.");
                }
                if (rebuilt)
                {
                    var store = new AnnotationStateStore(Field<string>("fileStatePath"));
                    using var saved = JsonDocument.Parse(File.ReadAllBytes(store.StatePath));
                    var state = saved.RootElement;
                    var proof = state.GetProperty("RazorEdits").EnumerateObject().Single().Value;
                    var original = proof.GetProperty("Analyzer").GetString();
                    var current = typeof(RazorSourceFile).Module.ModuleVersionId.ToString("N");
                    Check(original != current, "the rebuild must have a different analyzer identity");
                    Check(roots.Marked.Count == 0 && roots.GrayRoots.Count == 0
                        && HasColor(first.Source!, true) && !HasColor(second.Source!, false),
                        "a different analyzer identity holds the old diagram roots, not the explicit source mark");
                    var record = state.GetProperty("Diagrams").GetProperty(state.GetProperty("ActiveDiagram").GetString()!);
                    Check(record.GetProperty("Marked").EnumerateArray().Single().GetString() == first.Id
                        && record.GetProperty("GrayRoots").EnumerateArray().Single().GetString() == second.Id,
                        "the held marks remain on disk at the original nodes");
                    Console.WriteLine($"PASS same-source rebuild: saved MVID {original}, current MVID {current}, roots held, PID {Environment.ProcessId}.");
                    return;
                }
                if (tombstone)
                {
                    Check(roots.Marked.Count == 0 && roots.GrayRoots.Count == 0 && Paint().Length == 0,
                        "the newer clear tombstones must veto old valid Razor roots");
                    Console.WriteLine($"PASS Razor {stage}, PID {Environment.ProcessId}.");
                    return;
                }
                if (downgrade || reupgrade || cleared || stage == "razor-durable-no-proof")
                    Check(roots.Marked.Count == 0 && roots.GrayRoots.Count == 0 && Paint().Length == 0,
                        "a file without explicit proof still holds its partial roots");
                else
                    Check(roots.Marked.SetEquals([first.Id]) && roots.GrayRoots.SetEquals([second.Id])
                        && HasColor(first.Source!, true) && HasColor(second.Source!, false),
                        "independent process restores exact roots and source ranges");
                if (stage == "razor-durable-no-proof")
                {
                    var store = new AnnotationStateStore(Field<string>("fileStatePath"));
                    var priorSave = store.Read()!;
                    Check(Call("DescribeActiveRazorHold") as string == "保存記録に明示編集の証跡がありません。",
                        "the active Razor report identifies missing explicit-edit evidence");
                    Check(!HasSavedProof(store.StatePath) && priorSave.Diagrams.Values.Any(item => item.Marked.Length != 0),
                        "the fixture retained a proofless old mark before normal save");
                    Check((bool)Call("SaveFileState")!, "the normal save must actually commit");
                    var after = store.Read()!;
                    Check(after.Revision == priorSave.Revision + 1, "normal save revision was committed");
                    Check(!HasSavedProof(store.StatePath), "normal save must not certify held legacy roots");
                }
                if (publicationRace)
                {
                    var active = Field<MethodEntry>("method");
                    var review = Field<object>("sourceReview");
                    var restored = (IDictionary)review.GetType().GetProperty("Restored")!.GetValue(review)!;
                    var restore = type.GetMethod("RestoreReviewAnnotationsAsync", members)!;
                    var preparedType = restore.GetParameters()[2].ParameterType;
                    var prepared = Activator.CreateInstance(preparedType, members, null, [graph, Field<string>("mermaid")], null);
                    var key = (string)type.GetProperty("AnnotationKey", members)!.GetValue(window)!;
                    var store = new AnnotationStateStore(Field<string>("fileStatePath"));
                    var prior = store.Read()!.Revision;
                    await Program.Wait(() => ((IDictionary)review.GetType().GetProperty("Pending")!.GetValue(review)!).Count == 0,
                        "initial review workers are idle");
                    // Drop only the UI projection, not the authentic proof or the saved input.
                    // Explicitly start the real producer to test the publication path in isolation.
                    restored.Remove(active.Id);
                    using var gate = new MigrationRace.PublicationBarrier { EntryId = active.Id };
                    var restoring = (Task)restore.Invoke(window, [review, active, prepared, key])!;
                    try
                    {
                        await gate.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));
                        Check(!restoring.IsCompleted, "old Razor proof projection is held before publication");
                        Edit(first.Id, "gray");
                        var edited = store.Read()!;
                        Check(edited.Revision > prior && edited.Diagrams.Values.Any(row =>
                            row.Marked.Length == 0 && row.GrayRoots.ToHashSet().SetEquals([first.Id, second.Id])),
                            "new mark-to-gray edit committed while old proof was held");
                        // A cached projection could satisfy the early-out before the revision guard.
                        // Force just this cache miss to exercise that independent guard.
                        restored.Remove(active.Id);
                        gate.Release.TrySetResult();
                        await restoring.WaitAsync(TimeSpan.FromSeconds(30));
                        Check(gate.Attempts >= 2, "stale Razor proof projection must be recomputed against the new revision");
                        Check(Roots().Marked.Count == 0 && Roots().GrayRoots.SetEquals([first.Id, second.Id])
                            && store.Read()!.Revision == edited.Revision,
                            "released stale projection cannot change the live roots or committed revision");
                        File.WriteAllText(Path.Combine(output, "fixture-root.txt"), fixture);
                    }
                    finally { gate.Release.TrySetResult(); }
                }
                if (importProof)
                {
                    // A locally proved mark survives, but importing the export of that
                    // diagram must not renew the proof as if it were an explicit edit.
                    var key = (string)type.GetProperty("AnnotationKey", members)!.GetValue(window)!;
                    var export = Path.Combine(output, "import-existing-roots.json");
                    Call("ExportAnnotationsToFile", key, export);
                    var store = new AnnotationStateStore(Field<string>("fileStatePath"));
                    var beforeImport = store.Read()!;
                    var proof = ReadProof();
                    Check(proof is not null, "the fixture has committed edit evidence before import");
                    string? ReadProof()
                    {
                        using var json = JsonDocument.Parse(File.ReadAllBytes(store.StatePath));
                        return json.RootElement.TryGetProperty("RazorEdits", out var proofs)
                            && proofs.EnumerateObject().Count() == 1 ? proofs.GetRawText() : null;
                    }
                    var status = Field<TextBlock>("StatusText");
                    status.Text = "";
                    Call("ImportAnnotationsFromFile", key, export);
                    await Program.Wait(() => status.Text.StartsWith("注釈の読込結果", StringComparison.Ordinal),
                        "import completed while original certified roots were present");
                    var after = store.Read()!;
                    var importedHash = after.Originals.Except(beforeImport.Originals).Single();
                    Check(after.Revision > beforeImport.Revision && store.ReadOriginal(importedHash).SequenceEqual(File.ReadAllBytes(export))
                        && after.Receipts.Values.Any(r => r.OriginalHash == importedHash),
                        "import must be archived and the receipt actually committed");
                    Check(ReadProof() == proof,
                        "import must not mint or renew Razor edit evidence");
                    Check(Roots().Marked.SetEquals([first.Id]) && Roots().GrayRoots.SetEquals([second.Id]),
                        "import preserves the independently proved local roots");
                }
                if (native)
                {
                    await Program.Wait(() => Field<bool>("rendered"), "native WebView2 Razor render");
                    var web = Field<WebView2CompositionControl>("Web").CoreWebView2;
                    var wanted = JsonSerializer.Serialize(new { mark = first.Id, gray = second.Id });
                    var evaluate = """
                        (function(wanted) {
                            const marks = [...document.querySelectorAll("#graph [data-flow-id].marked")];
                            const grays = [...document.querySelectorAll("#graph [data-flow-id].grayed")];
                            const isTarget = (elements, id) => elements.some(e => e.dataset.flowId === id
                                && e.getBoundingClientRect().width > 0 && e.getBoundingClientRect().height > 0
                                && getComputedStyle(e).visibility === "visible");
                            return { mark: isTarget(marks, wanted.mark), gray: isTarget(grays, wanted.gray),
                                crossed: isTarget(marks, wanted.gray) || isTarget(grays, wanted.mark) };
                        })
                        """ + "(" + wanted + ")";
                    var until = DateTime.UtcNow.AddSeconds(15);
                    while (true)
                    {
                        var result = await web.ExecuteScriptAsync(evaluate).WaitAsync(TimeSpan.FromSeconds(5));
                        using var doc = JsonDocument.Parse(result);
                        var svg = doc.RootElement;
                        if (svg.GetProperty("mark").GetBoolean() && svg.GetProperty("gray").GetBoolean()
                            && !svg.GetProperty("crossed").GetBoolean())
                        {
                            Console.WriteLine($"WebView2 {web.Environment.BrowserVersionString}: {result}");
                            break;
                        }
                        if (DateTime.UtcNow >= until) throw new InvalidDataException("Expected the rendered mark and gray on their SVG nodes: " + result);
                        await Task.Delay(25);
                    }
                }
                if (clear || cleared)
                {
                    var key = (string)type.GetProperty("AnnotationKey", members)!.GetValue(window)!;
                    var export = Path.Combine(clear ? output : seeds!, "before-clear.json");
                    if (clear)
                    {
                        var priorStore = new AnnotationStateStore(Field<string>("fileStatePath"));
                        File.Copy(priorStore.StatePath, Path.Combine(output, "before-clear-v2.json"));
                        Call("ExportAnnotationsToFile", key, export);
                        Edit(first.Id, "clear");
                        Check(Roots().Marked.Count == 0 && Roots().GrayRoots.SetEquals([second.Id]),
                            "single clear does not clear the other root");
                        Check((bool)Call("ClearConfirmedAnnotations", key, true)!, "bulk clear actually commits");
                        File.WriteAllText(Path.Combine(output, "fixture-root.txt"), fixture);
                    }
                    var status = Field<TextBlock>("StatusText");
                    status.Text = "";
                    Call("ImportAnnotationsFromFile", key, export);
                    await Program.Wait(() => status.Text.StartsWith("注釈の読込結果", StringComparison.Ordinal),
                        "reimport older Razor export");
                    Check(Roots().Marked.Count == 0 && Roots().GrayRoots.Count == 0,
                        "reimport cannot resurrect the single or bulk cleared root");
                    var store = new AnnotationStateStore(Field<string>("fileStatePath"));
                    using var json = JsonDocument.Parse(File.ReadAllText(store.StatePath));
                    var root = json.RootElement;
                    Check(!root.GetProperty("RazorEdits").EnumerateObject().Any(),
                        "reimport and ordinary save did not create proof for cleared roots");
                }
                else if (conflict)
                {
                    var key = (string)type.GetProperty("AnnotationKey", members)!.GetValue(window)!;
                    var store = new AnnotationStateStore(Field<string>("fileStatePath"));
                    var committed = store.Read()!;
                    store.Commit(committed.CopyForEdit());
                    var disk = File.ReadAllBytes(store.StatePath);
                    Check(!(bool)Call("ClearConfirmedAnnotations", key, true)!, "stale writer cannot commit bulk clear");
                    Check(disk.SequenceEqual(File.ReadAllBytes(store.StatePath)), "failed clear leaves roots and proof together on disk");
                    Check(Field<TextBlock>("StatusText").Text.Contains("保存できません", StringComparison.Ordinal),
                        "failed clear does not display committed success");
                }
                else if (downgrade)
                {
                    var stateFile = Path.Combine(output, "profile", "file-states", "v2");
                    var previousRevision = SavedRevision(stateFile, expectProof: true);
                    Check((bool)Call("SaveFileState")!, "old application actually saved the project state");
                    Check(SavedRevision(stateFile, expectProof: false) == previousRevision + 1,
                        "old save commits a new revision without unknown proof fields");
                    File.WriteAllText(Path.Combine(output, "fixture-root.txt"), fixture);
                }
                else if (reupgrade)
                    SavedRevision(Path.Combine(output, "profile", "file-states", "v2"), expectProof: false);
                Console.WriteLine($"PASS Razor {stage}, PID {Environment.ProcessId}.");
                return;
            }
            Edit(first.Id, "mark");
            Edit(second.Id, "gray");
            Check(Roots().Marked.SetEquals([first.Id]) && Roots().GrayRoots.SetEquals([second.Id]),
                "initial edits recorded both explicit roots");
            try
            {
                await Program.Wait(() => HasColor(first.Source!, true) && HasColor(second.Source!, false)
                    && !ReviewUpdating(), "initial mark, gray paint and counts");
            }
            catch (TimeoutException)
            {
                Console.WriteLine($"first={first.Source}; second={second.Source}; paint={string.Join(", ", Paint())}; counts={Counts()}; updating={ReviewUpdating()}");
                throw;
            }
            if (boundary)
            {
                await Open("Fill.cshtml");
                var names = Field<ListBox>("MethodsBox").Items.Cast<MethodEntry>().Where(e =>
                    e.Name.StartsWith("fill", StringComparison.Ordinal)).Select(e => e.Name).ToArray();
                Check(names.Length == 2047 && names.Distinct(StringComparer.Ordinal).Count() == 2047,
                    "all independent annotation owners are present");
                var saved = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < names.Length; i++)
                {
                    var name = names[i];
                    var methods = Field<ListBox>("MethodsBox");
                    var target = methods.Items.Cast<MethodEntry>().Single(e => e.Name == name);
                    methods.SelectedItem = target;
                    await Program.Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method") == target, name);
                    var call = Field<FlowDiagram>("diagram").Nodes.Single(n => n.Label == "firstCheck()");
                    Edit(call.Id, "mark");
                    var files = Field<object>("annotationFiles");
                    var state = (PersistedAnnotationState)files.GetType().GetProperty("State")!.GetValue(files)!;
                    Check(state.ActiveDiagram is { } id && saved.Add(id) && state.Diagrams[id].Marked.Length == 1,
                        $"commit independent root {name}");
                    var total = saved.Count + 1;
                    if (total is not (1023 or 1024 or 1025 or 2048)) continue;
                    var store = new AnnotationStateStore(Field<string>("fileStatePath"));
                    using (var json = JsonDocument.Parse(File.ReadAllText(store.StatePath)))
                        Check(json.RootElement.GetProperty("RazorEdits").EnumerateObject().Count() == saved.Count,
                            "each edit has a committed independent proof");
                    await Open("A.cshtml");
                    Check(Roots().Marked.SetEquals([first.Id]) && Roots().GrayRoots.SetEquals([second.Id])
                        && HasColor(first.Source!, true) && HasColor(second.Source!, false),
                        $"original durable roots reopen at {total} record identities");
                    Console.WriteLine($"PASS Razor proof boundary {total}, PID {Environment.ProcessId}.");
                    if (total != 2048) await Open("Fill.cshtml");
                }
                return;
            }
            if (stage == "razor-durable-save")
            {
                Console.WriteLine($"PASS Razor {stage}, PID {Environment.ProcessId}.");
                return;
            }
            var before = Paint();
            var counts = Counts();

            await Open("B.cshtml");
            Check(Roots().Marked.Count == 0 && Roots().GrayRoots.Count == 0 && Paint().Length == 0, "identical offsets in B are untouched");
            await Open("A.cshtml");
            Check(Roots().Marked.SetEquals([first.Id]) && Roots().GrayRoots.SetEquals([second.Id]), "both explicit roots restore on A→B→A");
            Check(before.SequenceEqual(Paint()) && Counts() == counts, "exact source ranges, colors and both counts restore");
            Edit(first.Id, "clear");
            await Open("B.cshtml");
            await Open("A.cshtml");
            Check(Roots().Marked.Count == 0 && Roots().GrayRoots.SetEquals([second.Id])
                && !HasColor(first.Source!, true),
                "a cleared mark stays cleared after a second file switch");
            if (overview)
            {
                // A new session has no transient permission, and must use the committed proof.
                await (Task)Call("ChangeProjectAsync", Path.Combine(fixture, "Synthetic.csproj"),
                    new ProjectOptions("Release", "net9.0"), null, false, false)!;
                await Open("A.cshtml");
                Check(Roots().Marked.Count == 0 && Roots().GrayRoots.SetEquals([second.Id])
                    && !HasColor(first.Source!, true) && HasColor(second.Source!, false),
                    "a reloaded project restores the remaining gray root without resurrecting a cleared mark");
            }
            Console.WriteLine($"PASS Razor {(overview ? "page overview" : "browser function")} A→B→A: isolated roots, source paint, counts, and durable clear.");
        }
        finally { window.Close(); }

        static bool HasSavedProof(string statePath)
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(statePath));
            return json.RootElement.TryGetProperty("RazorEdits", out var proof) && proof.EnumerateObject().Any();
        }

        long SavedRevision(string directory, bool expectProof)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(directory, "*.json").Single()));
            var state = json.RootElement;
            var hasProof = state.TryGetProperty("RazorEdits", out var proof) && proof.EnumerateObject().Any();
            Check(hasProof == expectProof, "saved proof state matches the expected version");
            Check(state.GetProperty("Diagrams").EnumerateObject().Any(item =>
                item.Value.GetProperty("Marked").GetArrayLength() == 1
                && item.Value.GetProperty("GrayRoots").GetArrayLength() == 1), "old writer preserves unverified roots on disk");
            return state.GetProperty("Revision").GetInt64();
        }
        T Field<T>(string name) => (T)type.GetField(name, members)!.GetValue(window)!;
        async Task CheckFileAndMethodPresentation(string markedId)
        {
            await Open("B.cshtml");
            var a = Field<ProjectSession>("project").Files.Single(file => Path.GetFileName(file.Path) == "A.cshtml");
            Field<ListBox>("FilesBox").SelectedItem = a;
            await Program.Wait(() => !Field<bool>("busy") && Field<ProjectFile?>("currentFile") == a
                && Field<MethodEntry?>("method")?.Name == "review" && Field<bool>("rendered") && !ReviewUpdating(),
                "file switch restores A:review without method selection");
            var fileView = await Presentation();
            var methods = Field<ListBox>("MethodsBox");
            var current = Field<MethodEntry>("method");
            methods.SelectedItem = methods.Items.Cast<MethodEntry>().Single(entry => entry.Name == "secondCheck");
            await Program.Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method")?.Name == "secondCheck"
                && Field<bool>("rendered"), "switch to secondCheck");
            methods.SelectedItem = current;
            await Program.Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method") == current
                && Field<bool>("rendered") && !ReviewUpdating(), "method switch returns to A:review");
            var methodView = await Presentation();
            Check(fileView == methodView, "file and method return use the same layout, displayed nodes, and marks");
            Check(Roots().Marked.Contains(markedId), "matching presentation keeps explicit review progress");

            async Task<(string Layout, string Svg)> Presentation()
            {
                var web = Field<WebView2CompositionControl>("Web").CoreWebView2;
                var rendered = await web.ExecuteScriptAsync("""
                    JSON.stringify([...document.querySelectorAll("#graph [data-flow-id]")].map(node => [
                        node.dataset.flowId, node.getAttribute("aria-label") || node.textContent,
                        node.querySelector(":scope > rect, :scope > polygon, :scope > path, :scope > circle")?.localName,
                        node.classList.contains("marked"), node.classList.contains("grayed")
                    ]).sort((a, b) => a[0].localeCompare(b[0])))
                    """);
                Check(rendered is not "null" and not "\"[]\"", "presentation has real WebView2 nodes");
                return (Field<string>("renderedLayout"), rendered);
            }
        }

        async Task CheckOverlappingPreviewRenders()
        {
            await Program.Wait(() => Field<bool>("rendered"), "initial Mermaid fixture");
            var web = Field<WebView2CompositionControl>("Web").CoreWebView2;
            await web.ExecuteScriptAsync("""
                (() => {
                    const api = window.flowMermaid;
                    let release;
                    const pending = new Promise(resolve => { release = resolve; });
                    const counts = window.flowReplayRace = { calls: 0, seen: 0, release };
                    const observe = event => { if (event.data.type === "render") counts.seen++; };
                    window.chrome.webview.addEventListener("message", observe);
                    counts.restore = () => {
                        window.chrome.webview.removeEventListener("message", observe);
                        window.flowMermaid = api;
                        delete window.flowReplayRace;
                    };
                    window.flowMermaid = {
                        initialize: (...args) => api.initialize(...args),
                        render: async (...args) => {
                            counts.calls++;
                            await pending;
                            // Run the real Mermaid renderer on a deterministic tiny graph. The
                            // application fixture's real SVG is restored before checking marks.
                            return api.render(args[0], "flowchart TD\n q([ready])");
                        }
                    };
                })()
                """);
            try
            {
                Call("RequestRender", false);
                await WaitScript("window.flowReplayRace.calls === 1");
                Call("RequestRender", false); // same graph, as when file state restores its view
                await WaitScript("window.flowReplayRace.seen === 2");
                await web.ExecuteScriptAsync("window.flowReplayRace.release()");
                await Program.Wait(() => Field<bool>("rendered"), "latest overlapping preview ready");
                Check(Field<string>("renderedLayout") == "mermaid",
                    "view replay while Mermaid is pending must not switch the same graph to the large renderer");
                Check(await web.ExecuteScriptAsync("window.flowReplayRace.calls") == "1", "one native Mermaid render per in-flight graph");
            }
            finally
            {
                await web.ExecuteScriptAsync("window.flowReplayRace?.release(); window.flowReplayRace?.restore()");
            }
            Call("RequestRender", false);
            await Program.Wait(() => Field<bool>("rendered"), "real fixture redraw after renderer race");

            async Task WaitScript(string expression)
            {
                var until = DateTime.UtcNow.AddSeconds(3);
                while (await web.ExecuteScriptAsync(expression).WaitAsync(TimeSpan.FromSeconds(2)) != "true")
                {
                    Check(DateTime.UtcNow < until, "missing preview gate: " + expression);
                    await Task.Delay(10);
                }
            }
        }

        object? Call(string name, params object?[] args) => type.GetMethod(name, members)!.Invoke(window, args);
        void Edit(string id, string action) => Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id, action }));
        void Check(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
        (string Source, string Diagram) Counts() =>
            (Field<TextBlock>("SourceReviewLabel").Text, Field<TextBlock>("DiagramReviewLabel").Text);
        NodeAnnotations Roots()
        {
            var key = (string)type.GetProperty("AnnotationKey", members)!.GetValue(window)!;
            return Field<Dictionary<string, NodeAnnotations>>("annotationHistory").GetValueOrDefault(key) ?? new();
        }
        bool ReviewUpdating()
        {
            var review = Field<object>("sourceReview");
            return (bool)review.GetType().GetProperty("Updating")!.GetValue(review)!;
        }
        bool HasColor(SourceRange source, bool marked) =>
            Paint().Any(span => span.Marked == marked && span.Offset <= source.Offset
                && span.Offset + span.Length >= source.Offset + source.Length);
        (int Offset, int Length, bool Marked)[] Paint()
        {
            var colorizer = Field<object>("editorAnnotations");
            var spans = (IEnumerable)colorizer.GetType().GetField("ranges", members)!.GetValue(colorizer)!;
            return spans.Cast<object>().Select(span => ((int)span.GetType().GetProperty("StartOffset")!.GetValue(span)!,
                (int)span.GetType().GetProperty("Length")!.GetValue(span)!,
                (bool)span.GetType().GetProperty("Marked")!.GetValue(span)!)).ToArray();
        }
        async Task Open(string name)
        {
            var file = Field<ProjectSession>("project").Files.Single(f => Path.GetFileName(f.Path) == name);
            Field<ListBox>("FilesBox").SelectedItem = file;
            await Program.Wait(() => !Field<bool>("busy") && Field<ProjectFile?>("currentFile") == file, $"open {name}");
            var methods = Field<ListBox>("MethodsBox");
            var entry = methods.Items.Cast<MethodEntry>().Single(m => overview ? m.Id == -1 : m.Name == "review");
            methods.SelectedItem = entry;
            await Program.Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method") == entry, $"open {name}:review");
            var review = Field<object>("sourceReview");
            await Program.Wait(() => review.GetType().GetProperty("Snapshot")!.GetValue(review) is { } work
                && ((Task)work.GetType().GetProperty("Task")!.GetValue(work)!).IsCompletedSuccessfully
                && !(bool)review.GetType().GetProperty("Updating")!.GetValue(review)!, $"publish {name} review");
        }
    }
}
