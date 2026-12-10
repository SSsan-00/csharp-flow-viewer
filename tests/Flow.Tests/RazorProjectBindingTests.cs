using Flow.Analysis;
using Flow.Model;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

/// <summary>Exercises handler resolution in process, separately from the MSBuild integration tests.</summary>
[TestClass]
public sealed class RazorProjectBindingTests
{
    [TestMethod]
    [DataRow("")]
    [DataRow("@model MissingPageModel")]
    public async Task UnresolvedPageModelAllowsExactLocalBrowserRestoreButNotMigration(string modelDirective)
    {
        var root = Directory.CreateTempSubdirectory("cfv-local-razor-").FullName;
        try
        {
            var source = $$"""
                @page
                {{modelDirective}}
                <script>
                function first() {}
                function second() {}
                function review() { first(); second(); }
                function submit() {
                    var xhr = new XMLHttpRequest();
                    xhr.open("POST", "?handler=Save", true);
                    xhr.send();
                }
                </script>
                """;
            var pagePath = Path.Combine(root, "A.cshtml");
            var otherPath = Path.Combine(root, "B.cshtml");
            await File.WriteAllTextAsync(pagePath, source);
            await File.WriteAllTextAsync(otherPath, source);
            using var workspace = new AdhocWorkspace();
            var projectPath = Path.Combine(root, "Synthetic.csproj");
            var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(),
                "Synthetic", "Synthetic", LanguageNames.CSharp, filePath: projectPath,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));
            using var session = new ProjectSession(MSBuildWorkspace.Create(), project, [], null,
                new ProjectOptions("Debug", "net9.0"), [pagePath, otherPath]);
            Task<RazorSourceFile> Load(string file) =>
                session.ReadRazorAsync(session.Files.Single(item => item.Path == file), CancellationToken.None);

            var (first, firstGraph) = Prepare(await Load(pagePath));
            var mark = firstGraph.Nodes.Single(node => node.TargetMethod is not null && node.Label.Contains("first")).Id;
            var gray = firstGraph.Nodes.Single(node => node.TargetMethod is not null && node.Label.Contains("second")).Id;
            var saved = AnnotationMatcher.Capture(first, new() { Marked = [mark], GrayRoots = [gray] }, null, null);
            saved = JsonSerializer.Deserialize<AnchoredDiagramState>(JsonSerializer.Serialize(saved))!;
            var (other, _) = Prepare(await Load(otherPath));
            Assert.IsEmpty(AnnotationMatcher.RestoreExactLocalRazor(saved, other).Roots.Marked);
            var reopened = await Load(pagePath);
            var (same, _) = Prepare(reopened);
            var browser = reopened.Entries.Single(e => e.Name == "review");
            Assert.AreEqual(modelDirective.Length == 0 ? "razor-browser-no-model-v1" : null,
                reopened.ExactLocalAnnotationReason(browser.Id, reopened.Analyze(browser.Id)));
            Assert.IsNull(reopened.ExactLocalAnnotationReason(-1, reopened.Analyze(-1)),
                "the overview has an HTTP request and cannot ignore the missing PageModel");
            Assert.IsEmpty(AnnotationMatcher.Match(saved, same).Roots.Marked, "import/migration stays conservative");
            var restored = AnnotationMatcher.RestoreExactLocalRazor(saved, same);
            CollectionAssert.AreEqual(new[] { mark }, restored.Roots.Marked.ToArray());
            CollectionAssert.AreEqual(new[] { gray }, restored.Roots.GrayRoots.ToArray());
            Assert.IsFalse(reopened.CanRestoreExactLocalAnnotation(-1));
            Assert.IsFalse(reopened.CanRestoreExactLocalAnnotation(reopened.Entries.Single(e => e.Name == "submit").Id));

            await File.WriteAllTextAsync(pagePath, source.Replace("first();", "FIRST();"));
            Assert.IsEmpty(AnnotationMatcher.RestoreExactLocalRazor(saved, Prepare(await Load(pagePath)).Prepared).Roots.Marked);
            await File.WriteAllTextAsync(pagePath, source + "\n<script src=\"/missing.js\"></script>");
            var incomplete = await Load(pagePath);
            Assert.IsFalse(incomplete.CanRestoreExactLocalAnnotation(incomplete.Entries.Single(e => e.Name == "review").Id));
            Assert.IsNull(incomplete.ExactLocalAnnotationReason(-1, incomplete.Analyze(-1)),
                "a script read failure is not complete dependency evidence");
            var simple = """
                @page
                <button type="button" onclick="first()">Check</button>
                <script>function first() {}</script>
                """;
            await File.WriteAllTextAsync(pagePath, simple);
            var overview = await Load(pagePath);
            Assert.AreEqual("razor-static-overview-no-model-v1",
                overview.ExactLocalAnnotationReason(-1, overview.Analyze(-1)));
            await File.WriteAllTextAsync(pagePath, simple + "\n<script src=\"/missing.js\"></script>");
            var unavailable = await Load(pagePath);
            Assert.IsFalse(unavailable.AnnotationInput!.Complete);
            Assert.IsNull(unavailable.ExactLocalAnnotationReason(-1, unavailable.Analyze(-1)),
                "a missing script without HTTP must not be treated as a verified absence of PageModel");
            await File.WriteAllTextAsync(pagePath, simple.Replace("type=\"button\" ", ""));
            var unresolvedForm = await Load(pagePath);
            Assert.IsNull(unresolvedForm.ExactLocalAnnotationReason(-1, unresolvedForm.Analyze(-1)),
                "a default-submit button without a known form stays ineligible");
            await File.WriteAllTextAsync(pagePath, simple + string.Concat(Enumerable.Repeat(
                "\n<button type=\"button\" onclick=\"first()\">Check</button>", 200)));
            var truncated = await Load(pagePath);
            var truncatedGraph = truncated.Analyze(-1);
            Assert.IsTrue(truncatedGraph.IsPartial && truncatedGraph.IncompleteAnnotationEvidence);
            Assert.IsNull(truncated.ExactLocalAnnotationReason(-1, truncatedGraph));
            var named = simple.Replace("@page", "@page\n@model Fixture.UnavailableModel");
            const string rawReason = "razor-authored-js-raw-value-candidate-v1";
            var raw = named.Replace("function first() {}", """
                function first() {
                @if (Model.Enabled) {
                @:if (status === "@Html.Raw(Model.Value)") { apply(@Html.Raw(Json.Serialize(Model.Number))); }
                }
                }
                """);
            // A fully understood Raw projection in a sibling function must not make the
            // selected function's unchanged explicit mark depend on selecting the overview.
            var twoRawFunctions = raw.Replace("</script>", """
                function second() {
                @if (Model.Enabled) {
                @:if (status === "@Html.Raw(Model.Other)") { apply(@Html.Raw(Json.Serialize(Model.Other))); }
                }
                }
                </script>
                """, StringComparison.Ordinal);
            await File.WriteAllTextAsync(pagePath, twoRawFunctions);
            var twoRaw = await Load(pagePath);
            var selected = twoRaw.Entries.Single(entry => entry.Name == "first");
            var functionGraph = twoRaw.Analyze(selected.Id);
            Assert.AreEqual(rawReason, twoRaw.ExactLocalAnnotationReason(-1, twoRaw.Analyze(-1)),
                "all generated value slots are proven in the authored overview");
            Assert.AreEqual(rawReason, twoRaw.ExactLocalAnnotationReason(selected.Id, functionGraph),
                "a separately proven sibling value slot should not invalidate this unchanged candidate");
            await File.WriteAllTextAsync(pagePath, twoRawFunctions.Replace(
                "apply(@Html.Raw(Json.Serialize(Model.Other)))", "@Html.Raw(Model.OtherCode)", StringComparison.Ordinal));
            var unknownSibling = await Load(pagePath);
            var unknownSelected = unknownSibling.Entries.Single(entry => entry.Name == "first");
            Assert.IsNull(unknownSibling.ExactLocalAnnotationReason(unknownSelected.Id, unknownSibling.Analyze(unknownSelected.Id)),
                "arbitrary sibling output cannot pass the page witness");
            var mixed = raw.Replace("@Html.Raw(Model.Value)", "@Model.Value", StringComparison.Ordinal);
            var mixedDynamicMember = mixed.Replace("apply(@Html.Raw(Json.Serialize(Model.Number)));",
                """window["@Model.Member"](); apply(@Html.Raw(Json.Serialize(Model.Number)));""", StringComparison.Ordinal);
            foreach (var (candidate, expected) in new (string, string?)[]
            {
                (named, "razor-overview-closed-conditionals-model-not-found-v1"),
                (named.Replace("<button", "@if (Model.Enabled && !Model.Disabled) {\n<button")
                    .Replace("</button>", "</button>\n}"), "razor-overview-closed-conditionals-model-not-found-v1"),
                (named.Replace("<button", "@if (Model.Check()) {\n<button").Replace("</button>", "</button>\n}"), null),
                (named + "\n@Html.Raw(Model.Script)", null),
                (raw, rawReason),
                (mixed, rawReason),
                (mixed.Replace("@Model.Value", "@Model.GetValue()", StringComparison.Ordinal), null),
                (mixedDynamicMember, null),
                (raw.Replace("status === \"@Html.Raw(Model.Value)\"", "@Html.Raw(Json.Serialize(Model.Enabled))"), rawReason),
                (raw + "\n@Html.Raw(Model.Script)", null),
                (raw + "\n<script src=\"/missing.js\"></script>", null),
                (raw + "\n<form method=\"post\"></form>", null),
                (raw.Replace("apply(@Html.Raw(Json.Serialize(Model.Number)))", "@Html.Raw(Model.Code)"), null),
                (raw.Replace("apply(", "eval("), null),
                (raw.Replace("status === ", "status ==== "), null),
                (raw.Replace("Model.Enabled", "Model.Check()"), null),
                (named + "\n<p>@Model.Description</p>", null),
                (named + "\n<script src=\"/missing.js\"></script>", null),
                (named + "\n<form method=\"post\"></form>", null),
                (named.Replace("function first() {}", """
                    function first() {
                        var xhr = new XMLHttpRequest();
                        xhr.open("POST", "?handler=Save", true);
                        xhr.send();
                    }
                    """), null),
                (named.Replace("Fixture.UnavailableModel", "Fixture.UnavailableModel<int>"), null)
            })
            {
                await File.WriteAllTextAsync(pagePath, candidate);
                var parsed = await Load(pagePath);
                Assert.AreEqual(expected, parsed.ExactLocalAnnotationReason(-1, parsed.Analyze(-1)), candidate);
                Assert.IsFalse(parsed.AnnotationInput!.Complete, "local evidence must not grant migration permission");
                if (expected != rawReason) continue;
                var function = parsed.Entries.Single(entry => entry.Name == "first");
                var graph = parsed.Analyze(function.Id);
                Assert.IsTrue(graph.IsPartial && graph.IncompleteAnnotationEvidence);
                Assert.AreEqual(rawReason, parsed.ExactLocalAnnotationReason(function.Id, graph));
                var rawMark = graph.Nodes.Single(node => node.Kind == NodeKind.Condition && node.GeneratedFrom is not null);
                var rawGray = graph.Nodes.Single(node => node.Kind == NodeKind.Call && node.GeneratedFrom is not null);
                Assert.IsNull(rawGray.TargetMethod);
                var input = parsed.AnnotationInput!;
                var scope = new AnnotationScope(projectPath, pagePath, "Razor", "Release", "net9.0", "",
                    input.Dependencies!, input.InputHash, false);
                var owner = new AnnotationOwner(function.Signature, function.Source.Offset, function.Source.Length, "razor-script");
                PreparedAnnotationDiagram Capture(RazorSourceFile page, FlowDiagram diagram) =>
                    AnnotationMatcher.Prepare(scope, owner, AnnotationMatcher.Projection, AnnotationMatcher.InputHash("layout"),
                        page.Text, diagram);
                var rawCurrent = Capture(parsed, graph);
                var record = AnnotationMatcher.Capture(rawCurrent, new NodeAnnotations { Marked = [rawMark.Id], GrayRoots = [rawGray.Id] }, null, null);
                var proof = RazorEditEvidence.Capture("raw", record, 1, rawReason, "analyzer", [rawMark.Id], [rawGray.Id])!;
                var rawReopened = await Load(pagePath);
                var again = Capture(rawReopened, rawReopened.Analyze(function.Id));
                Assert.IsEmpty(AnnotationMatcher.Match(record, again).Roots.Marked, "never migrate a candidate as confirmed");
                var replay = AnnotationMatcher.RestorePersistedLocalRazor(record, again, proof, "raw", 1, rawReason, "analyzer");
                CollectionAssert.AreEqual(new[] { rawMark.Id }, replay.Roots.Marked.ToArray());
                CollectionAssert.AreEqual(new[] { rawGray.Id }, replay.Roots.GrayRoots.ToArray());
                var changed = Capture(rawReopened, graph with { Edges = graph.Edges.Skip(1).ToArray() });
                Assert.IsEmpty(AnnotationMatcher.RestorePersistedLocalRazor(record, changed, proof, "raw", 1, rawReason, "analyzer").Roots.Marked);
            }
            const string requestMarkup = """

                <form method="post"></form>
                <script>
                function sendRequest() {
                    var xhr = new XMLHttpRequest();
                    xhr.open("POST", "?handler=Save", true);
                    xhr.send();
                }
                </script>
                """;
            const string independentReason = "razor-authored-js-raw-value-independent-request-v1";
            await File.WriteAllTextAsync(pagePath, mixed + requestMarkup);
            var withRequests = await Load(pagePath);
            var independent = withRequests.Entries.Single(entry => entry.Name == "first");
            var independentGraph = withRequests.Analyze(independent.Id);
            Assert.IsTrue(independentGraph.IsExactRazorRawValueCandidate, "the value-slot graph itself is already proven");
            Assert.IsTrue(withRequests.Entries.Any(entry => entry.Name == "submit"), "the form contributes a request candidate");
            Assert.IsTrue(withRequests.Analyze(-1).Edges.Any(edge => edge.Label == "JavaScript 内のHTTP候補"),
                "the separate XHR is actually indexed");
            Assert.IsNull(withRequests.ExactLocalAnnotationReason(-1, withRequests.Analyze(-1)),
                "the page overview still contains unresolved server context");
            Assert.AreEqual(independentReason, withRequests.ExactLocalAnnotationReason(independent.Id, independentGraph),
                "unrelated browser and form requests may not discard exact evidence for the selected function");
            await File.WriteAllTextAsync(pagePath, mixed.Replace("function first() {",
                "function first() { sendRequest();\n", StringComparison.Ordinal) + requestMarkup);
            var callsRequest = await Load(pagePath);
            var caller = callsRequest.Entries.Single(entry => entry.Name == "first");
            var callerGraph = callsRequest.Analyze(caller.Id);
            var sender = callsRequest.Entries.Single(entry => entry.Name == "sendRequest");
            Assert.IsTrue(callerGraph.Nodes.Any(node => node.TargetMethod == sender.Id
                || node.CallTargets?.Any(target => target.Method == sender.Id) == true),
                "the sender is a verified direct call target");
            Assert.IsNull(callsRequest.ExactLocalAnnotationReason(caller.Id, callerGraph),
                "a function calling the recognized sender is not independent");
            await File.WriteAllTextAsync(pagePath, mixed + requestMarkup + "\n@Html.Raw(Model.Script)");
            var extraOutput = await Load(pagePath);
            var unverified = extraOutput.Entries.Single(entry => entry.Name == "first");
            Assert.IsNull(extraOutput.ExactLocalAnnotationReason(unverified.Id, extraOutput.Analyze(unverified.Id)),
                "unrelated requests do not permit unverified output");

            foreach (var (registration, allowed) in new[]
            {
                ("$('#target').on('click', first);", true),
                ("$('#target').on(String(window.name), first);", false),
                ("$('#target').bind(String(window.name), first);", false),
                ("$('#target').delegate('.child', String(window.name), first);", false),
                ("document.getElementById('target').addEventListener(String(window.name), first);", false)
            })
            {
                // There is always a separate fixed event that could otherwise get proof.
                var candidate = simple.Replace("<button ", "<button id=\"target\" ")
                    .Replace("</script>", registration + "</script>");
                await File.WriteAllTextAsync(pagePath, candidate);
                var parsed = await Load(pagePath);
                Assert.AreEqual(allowed, parsed.ExactLocalAnnotationReason(-1, parsed.Analyze(-1)) is not null,
                    registration);
            }

            (PreparedAnnotationDiagram Prepared, FlowDiagram Graph) Prepare(RazorSourceFile page)
            {
                var input = page.AnnotationInput!;
                Assert.IsFalse(input.Complete, "the project still has an unresolved PageModel");
                Assert.IsNotNull(input.Dependencies);
                var entry = page.Entries.Single(e => e.Name == "review");
                Assert.IsTrue(page.CanRestoreExactLocalAnnotation(entry.Id));
                var graph = page.Analyze(entry.Id);
                Assert.IsFalse(graph.IsPartial || graph.IncompleteAnnotationEvidence);
                var scope = new AnnotationScope(projectPath, page.FilePath, "Razor", "Debug", "net9.0", "",
                    input.Dependencies, input.InputHash, input.Complete);
                var owner = new AnnotationOwner(entry.Signature, entry.Source.Offset, entry.Source.Length, "razor-script");
                return (AnnotationMatcher.Prepare(scope, owner, AnnotationMatcher.Projection, new string('A', 64),
                    page.Text, graph), graph);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("Example.Pages", "OrderModel")]
    [DataRow("Example", "Pages.OrderModel")]
    [DataRow("Unrelated", "global::Example.Pages.OrderModel")]
    public async Task ResolvesModelScopeAndInheritedHandlers(string pageNamespace, string modelName)
    {
        var root = Path.Combine(Path.GetTempPath(), "cfv-binding-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var pagePath = Path.Combine(root, "Order.cshtml");
            var pageText = $$"""
                @page
                @namespace {{pageNamespace}}
                @model {{modelName}}
                <form method="post">
                    <button asp-page-handler="Save">Save</button>
                    <button asp-page-handler="Override">Override</button>
                    <button asp-page-handler="Ignored">Ignored</button>
                    <button asp-page-handler="InheritedIgnored">InheritedIgnored</button>
                    <button asp-page-handler="Private">Private</button>
                    <button asp-page-handler="Static">Static</button>
                </form>
                """;
            await File.WriteAllTextAsync(pagePath, pageText);
            await File.WriteAllTextAsync(Path.Combine(root, "_ViewImports.cshtml"), """
                @addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers
                @using Example.Other
                """);
            var sources = new Dictionary<string, string>
            {
                ["BaseHandlers.cs"] = """
                    using Microsoft.AspNetCore.Mvc.RazorPages;
                    namespace Example.Pages;
                    public class BaseHandlers : PageModel
                    {
                        public void OnPostSave() { }
                        public virtual void OnPostOverride() { }
                        [NonHandler] public void OnPostIgnored() { }
                        [NonHandler] public virtual void OnPostInheritedIgnored() { }
                        private void OnPostPrivate() { }
                        public static void OnPostStatic() { }
                    }
                    """,
                ["Order.cshtml.cs"] = """
                    namespace Example.Pages;
                    public class OrderModel : BaseHandlers
                    {
                        public override void OnPostOverride() { }
                        public override void OnPostInheritedIgnored() { }
                    }
                    """,
                ["OtherModels.cs"] = """
                    namespace Example { public class OrderModel : Microsoft.AspNetCore.Mvc.RazorPages.PageModel { } }
                    namespace Example.Other { public class OrderModel : Microsoft.AspNetCore.Mvc.RazorPages.PageModel { } }
                    """
            };
            using var workspace = new AdhocWorkspace();
            var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(),
                "Example", "Example", LanguageNames.CSharp, filePath: Path.Combine(root, "Example.csproj"),
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                metadataReferences: FrameworkReferences()));
            foreach (var (name, code) in sources)
            {
                var filePath = Path.Combine(root, name);
                await File.WriteAllTextAsync(filePath, code);
                project = project.AddDocument(name, SourceText.From(code), filePath: filePath).Project;
            }
            var compilation = await project.GetCompilationAsync();
            Assert.IsNotNull(compilation);
            var errors = compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
            Assert.IsEmpty(errors, string.Join(Environment.NewLine, errors.Select(diagnostic => diagnostic.ToString())));

            // Construct the session from an already evaluated Roslyn project. This does not use a
            // BuildHost, and does not replace the separate end-to-end ProjectLoader tests.
            using var session = new ProjectSession(MSBuildWorkspace.Create(), project, [], null,
                new ProjectOptions("Debug", "net9.0"), [pagePath]);
            var page = await session.ReadRazorAsync(session.Files.Single(file => file.IsRazor), CancellationToken.None);
            var modelPath = Path.Combine(root, "Order.cshtml.cs");
            var basePath = Path.Combine(root, "BaseHandlers.cs");
            var model = await session.ReadAsync(session.Files.Single(file => file.Path == modelPath), CancellationToken.None);
            var baseModel = await session.ReadAsync(session.Files.Single(file => file.Path == basePath), CancellationToken.None);
            var links = page.Entries.SelectMany(entry => page.Analyze(entry.Id).Nodes)
                .Where(node => node.TargetFilePath?.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) == true)
                .DistinctBy(node => (node.TargetFilePath, node.TargetMethod)).ToArray();
            var inherited = baseModel.Methods.Single(method => method.Name == "OnPostSave");
            var overridden = model.Methods.Single(method => method.Name == "OnPostOverride");

            Assert.DoesNotContain(message => message.StartsWith("解析は部分的", StringComparison.Ordinal), page.Notices);
            CollectionAssert.AreEquivalent(new[] { (basePath, (int?)inherited.Id), (modelPath, (int?)overridden.Id) },
                links.Select(node => (node.TargetFilePath!, node.TargetMethod)).ToArray());
            Assert.IsTrue(links.All(node => node.Source?.FilePath == pagePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ExternalLinkedViewReportsMissingLogicalImportContext()
    {
        var root = Path.Combine(Path.GetTempPath(), "cfv-linked-binding-" + Guid.NewGuid());
        var projectDirectory = Directory.CreateDirectory(Path.Combine(root, "Project")).FullName;
        var sharedDirectory = Directory.CreateDirectory(Path.Combine(root, "Shared")).FullName;
        try
        {
            var linkedPath = Path.Combine(sharedDirectory, "View.cshtml");
            await File.WriteAllTextAsync(linkedPath, "<p>Linked view</p>");
            await File.WriteAllTextAsync(Path.Combine(projectDirectory, "_ViewImports.cshtml"), "@namespace NotAutomaticallyInherited");
            using var workspace = new AdhocWorkspace();
            var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(),
                "Example", "Example", LanguageNames.CSharp, filePath: Path.Combine(projectDirectory, "Example.csproj")));
            using var session = new ProjectSession(MSBuildWorkspace.Create(), project, [], null,
                new ProjectOptions("Debug", "net9.0"), [linkedPath]);
            var page = await session.ReadRazorAsync(Assert.ContainsSingle(session.Files), CancellationToken.None);

            Assert.Contains(message => message.StartsWith("解析は部分的", StringComparison.Ordinal)
                && message.Contains("_ViewImports", StringComparison.Ordinal), page.Notices);
            Assert.IsNotEmpty(page.Analyze(-1).Nodes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static IEnumerable<MetadataReference> FrameworkReferences()
    {
        // FrameworkReference で宣言した ASP.NET Core も含め、実行ホストが解決した
        // マネージドアセンブリだけを使う。ランタイム配下のネイティブ DLL は列挙しない。
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .DistinctBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path));
    }
}
