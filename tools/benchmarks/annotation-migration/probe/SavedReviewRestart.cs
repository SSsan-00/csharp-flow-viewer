using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Wpf;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;

internal static class SavedReviewRestart
{
    internal static async Task RunAsync(string stage, string input, string output, string seeds)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        const string razorText = "@* review A *@\n<script>function a() {} function b() {} function review(ok) { if (ok) a(); else b(); }</script>";
        var save = stage == "save";
        var fixture = save ? Path.Combine(output, "fixture") : File.ReadAllText(Path.Combine(seeds, "fixture-root.txt"));
        if (save)
        {
            Directory.CreateDirectory(fixture);
            foreach (var file in new[] { "Synthetic.csproj", "NuGet.Config", "global.json" })
                File.Copy(Path.Combine(input, file), Path.Combine(fixture, file));
        }
        else
        {
            var old = Path.Combine(seeds, "profile");
            var current = Path.Combine(output, "profile");
            File.Copy(Path.Combine(old, "last-project.json"), Path.Combine(current, "last-project.json"));
            Program.CopyStateFiles(Path.Combine(old, "file-states", "v2"), Path.Combine(current, "file-states", "v2"));
        }
        var razor = Path.Combine(fixture, "Review.cshtml");
        File.WriteAllText(razor, stage == "code" ? razorText.Replace("if (ok)", "if (!ok)", StringComparison.Ordinal)
            : stage is "comment" or "clear" ? razorText.Replace("review A", "review B", StringComparison.Ordinal) : razorText);
        File.WriteAllText(Path.Combine(output, "fixture-root.txt"), fixture);
        if (save)
        {
            File.WriteAllText(Path.Combine(fixture, "Other.cshtml"), "<script>function other() {}</script>");
            using var restore = Process.Start(new ProcessStartInfo("dotnet", "restore Synthetic.csproj")
                { WorkingDirectory = fixture, UseShellExecute = false })!;
            await restore.WaitForExitAsync();
            Check(restore.ExitCode == 0, "restore synthetic project");
        }
        var window = new MainWindow();
        window.Show();
        try
        {
            if (save)
            {
                await (Task)Call("ChangeProjectAsync", Path.Combine(fixture, "Synthetic.csproj"),
                    new ProjectOptions("Release", "net9.0"), null, false, false)!;
                var file = Field<ProjectSession>("project").Files.Single(f => f.Path == razor);
                Field<ListBox>("FilesBox").SelectedItem = file;
                await Program.Wait(() => !Field<bool>("busy") && Field<ProjectFile?>("currentFile") == file, "open snapshot source");
                var methods = Field<ListBox>("MethodsBox");
                methods.SelectedItem = methods.Items.Cast<MethodEntry>().Single(m => m.Name == "review");
            }
            await Program.Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method")?.Name == "review"
                && Field<bool>("rendered") && !Updating(), "restore live review");
            var node = Field<FlowDiagram>("diagram").Nodes.Single(n => n.Kind == NodeKind.Call && n.Label == "a()");
            var key = (string)typeof(MainWindow).GetProperty("AnnotationKey", flags)!.GetValue(window)!;
            if (save) Edit("mark");
            var roots = Field<Dictionary<string, NodeAnnotations>>("annotationHistory");
            var marked = roots.GetValueOrDefault(key)?.Marked.Contains(node.Id) == true;
            Check(marked == (stage is "save" or "unchanged" or "comment" or "clear"), "carry only across the safe source edit: " + stage);
            await VerifyCurrentWindow(marked);
            if (stage == "code")
            {
                var files = Field<ListBox>("FilesBox");
                var other = Field<ProjectSession>("project").Files.Single(f => f.Path == Path.Combine(fixture, "Other.cshtml"));
                var reviewed = Field<ProjectSession>("project").Files.Single(f => f.Path == razor);
                files.SelectedItem = other;
                await Program.Wait(() => !Field<bool>("busy") && Field<ProjectFile?>("currentFile") == other,
                    "open unrelated file without showing the prior review");
                Check(Application.Current.Windows.Count == 1, "opening an unrelated file does not open another window");
                files.SelectedItem = reviewed;
                await Program.Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method")?.Name == "review"
                    && Field<bool>("rendered") && !Updating(), "return to the current diagram");
                await VerifyCurrentWindow(expectedMark: false);
            }
            if (stage == "clear") Edit("clear");
            Console.WriteLine($"PASS review-snapshot-{stage} PID {Environment.ProcessId}.");
            void Edit(string action) => Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id = node.Id, action }));
            async Task VerifyCurrentWindow(bool expectedMark)
            {
                var web = Field<WebView2CompositionControl>("Web");
                var timer = Stopwatch.StartNew();
                while (timer.Elapsed < TimeSpan.FromSeconds(20))
                {
                    Check(Application.Current.Windows.Count == 1, "the live viewer never opens an archived window");
                    if (web.CoreWebView2 is { } core && await core.ExecuteScriptAsync($$"""
                        [...document.querySelectorAll("#graph .node")].some(n =>
                            (n.getAttribute("aria-label") || n.textContent).includes("a()")
                            && n.classList.contains("marked") === {{(expectedMark ? "true" : "false")}})
                        """).WaitAsync(TimeSpan.FromSeconds(5)) == "true")
                    {
                        Check(stage != "code" || Field<FlowDiagram>("diagram").Nodes.Any(n => n.Label.Contains("!ok", StringComparison.Ordinal)),
                            "the displayed diagram comes from the edited source");
                        return;
                    }
                    await Task.Delay(40);
                }
                throw new InvalidDataException("current marks were not drawn as expected in WebView2");
            }
        }
        finally { window.Close(); }
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, flags)!.GetValue(window)!;
        object? Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, flags)!.Invoke(window, args);
        bool Updating()
        {
            var review = Field<object>("sourceReview");
            return (bool)review.GetType().GetProperty("Updating")!.GetValue(review)!;
        }
        static void Check(bool ok, string message) { if (!ok) throw new InvalidDataException(message); }
    }
}
