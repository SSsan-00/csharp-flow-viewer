using System.Reflection;
using System.Text.Json;
using System.Windows.Controls;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;
using Microsoft.Web.WebView2.Wpf;

internal static class ScriptContextRestart
{
    internal static async Task RunAsync(string stage, string input, string output, string seeds)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        var save = stage == "script-context-save";
        var directory = Path.Combine(save ? output : seeds, "script-context-fixture");
        var profile = Path.Combine(output, "profile");
        var projectPath = Path.Combine(directory, "Synthetic.csproj");
        var pagePath = Path.Combine(directory, "Review.cshtml");
        if (save)
        {
            Directory.CreateDirectory(Path.Combine(directory, "wwwroot"));
            foreach (var name in new[] { "Synthetic.csproj", "NuGet.Config", "global.json" })
                File.Copy(Path.Combine(input, name), Path.Combine(directory, name));
            File.WriteAllText(Path.Combine(directory, "Review.cshtml.cs"), """
                namespace Fixture;
                public class ReviewModel : Microsoft.AspNetCore.Mvc.RazorPages.PageModel {}
                """);
            File.WriteAllText(pagePath, """
                @page
                @model global::Fixture.ReviewModel
                <script src="/review.js"></script>
                <script>
                function pageCheck() {}
                function startReview() { review(); }
                </script>
                """);
            File.WriteAllText(Path.Combine(directory, "wwwroot", "review.js"), """
                function secondCheck() {}
                function review() { pageCheck(); secondCheck(); }
                """);
        }
        else
        {
            File.Copy(Path.Combine(seeds, "profile", "last-project.json"), Path.Combine(profile, "last-project.json"));
            ClearRestart.CopyV2(Path.Combine(seeds, "profile", "file-states", "v2"), Path.Combine(profile, "file-states", "v2"));
        }

        var window = new MainWindow { Width = 1200, Height = 850, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            if (save)
            {
                await (Task)Call("ChangeProjectAsync", projectPath, new ProjectOptions("Release", "net9.0"), null, false, false)!;
                var page = Field<ListBox>("FilesBox").Items.Cast<ProjectFile>().Single(file => file.Path == pagePath);
                Field<ListBox>("FilesBox").SelectedItem = page;
                await Program.Wait(() => !Field<bool>("busy") && Field<ProjectFile?>("currentFile") == page, "open Razor page");
                Field<ListBox>("MethodsBox").SelectedItem = Field<ListBox>("MethodsBox").Items.Cast<MethodEntry>()
                    .Single(entry => entry.Name == "startReview");
                await Program.Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method")?.Name == "startReview",
                    "open Razor caller");
                var caller = Field<FlowDiagram>("diagram").Nodes.Single(node => node.Label == "review()");
                Call("SelectNode", caller, true);
                await (Task)Call("FollowSelectedAsync")!;
            }
            await Program.Wait(() => Field<MethodEntry?>("method")?.Name == "review" && Field<bool>("rendered"),
                "open saved external JavaScript function");
            var script = Field<JavaScriptSourceFile>("javaScriptSource");
            var graph = Field<FlowDiagram>("diagram");
            var first = graph.Nodes.Single(node => node.Label == "pageCheck()");
            var second = graph.Nodes.Single(node => node.Label == "secondCheck()");
            if (save)
            {
                Check(script.AnnotationInput is { Complete: true, Standalone: false }, "saved in a complete contextual analysis");
                Edit(first, "mark");
                Edit(second, "gray");
            }
            Check(first.TargetFilePath == pagePath, "startup restored the originating Razor binding of the external JavaScript");
            await Program.Wait(() =>
                Field<Dictionary<string, NodeAnnotations>>("annotationHistory")
                    .TryGetValue((string)typeof(MainWindow).GetProperty("AnnotationKey", members)!.GetValue(window)!, out var annotations)
                && annotations.Marked.SetEquals([first.Id]) && annotations.GrayRoots.SetEquals([second.Id]),
                "restore explicit roots after closing the writer");
            var web = Field<WebView2CompositionControl>("Web").CoreWebView2;
            var expression = $$"""
                (() => {
                    const nodes = [...document.querySelectorAll('#graph [data-flow-id]')];
                    return nodes.some(n => n.dataset.flowId === {{JsonSerializer.Serialize(first.Id)}} && n.classList.contains('marked'))
                        && nodes.some(n => n.dataset.flowId === {{JsonSerializer.Serialize(second.Id)}} && n.classList.contains('grayed'));
                })()
                """;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (await web.ExecuteScriptAsync(expression).WaitAsync(TimeSpan.FromSeconds(5)) != "true")
            {
                Check(DateTime.UtcNow < deadline, "actual SVG marks were not shown");
                await Task.Delay(25);
            }
        }
        finally { window.Close(); }
        Console.WriteLine($"PASS process {Environment.ProcessId}: {stage}, Razor binding and explicit WebView2 colors.");

        object? Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, members)!.Invoke(window, args);
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, members)!.GetValue(window)!;
        void Edit(FlowNode node, string action) => Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id = node.Id, action }));
        static void Check(bool condition, string name) { if (!condition) throw new InvalidDataException(name); }
    }
}
