using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;

internal static class CurrentAnnotationRestart
{
    internal static async Task RunAsync(bool save, string input, string output, string seeds)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var fixture = Path.Combine(save ? output : seeds, "current-fixture");
        var profile = Path.Combine(output, "profile");
        string[] files = ["Audit.cs", "Review.cshtml.cs", "Review.cshtml"];
        if (save)
        {
            Directory.CreateDirectory(fixture);
            foreach (var name in new[] { "Synthetic.csproj", "NuGet.Config", "global.json" })
                File.Copy(Path.Combine(input, name), Path.Combine(fixture, name));
            File.WriteAllText(Path.Combine(fixture, files[0]), """
                public class Audit {
                    public void Review(bool enabled) { if (enabled) First(); else Second(); }
                    private void First() {} private void Second() {}
                }
                """);
            File.WriteAllText(Path.Combine(fixture, files[1]), """
                namespace Demo;
                public class ReviewModel : Microsoft.AspNetCore.Mvc.RazorPages.PageModel {
                    public void OnGet(bool enabled) { if (enabled) First(); else Second(); }
                    private void First() {} private void Second() {}
                }
                """);
            File.WriteAllText(Path.Combine(fixture, files[2]), """
                @page
                @model Demo.ReviewModel
                <script>
                function first() {}
                function second() {}
                function review(enabled) { if (enabled) first(); else second(); }
                </script>
                """);
            var compiler = new ProcessStartInfo("dotnet") { WorkingDirectory = fixture, UseShellExecute = false };
            compiler.ArgumentList.Add("restore");
            compiler.ArgumentList.Add("Synthetic.csproj");
            using var restore = Process.Start(compiler)!;
            await restore.WaitForExitAsync();
            Check(restore.ExitCode == 0, "restore only the isolated fixture project");
        }
        else
        {
            var previousProfile = Path.Combine(seeds, "profile");
            File.Copy(Path.Combine(previousProfile, "last-project.json"), Path.Combine(profile, "last-project.json"));
            Program.CopyStateFiles(Path.Combine(previousProfile, "file-states", "v2"), Path.Combine(profile, "file-states", "v2"));
        }

        var window = new MainWindow();
        window.Show();
        try
        {
            if (save)
            {
                await (Task)Call("ChangeProjectAsync", Path.Combine(fixture, "Synthetic.csproj"),
                    new ProjectOptions("Release", "net9.0"), null, false, false)!;
                for (var i = 0; i < files.Length; i++)
                {
                    await Open(i);
                    var initial = Nodes(i);
                    var mark = initial.First;
                    var gray = initial.Second;
                    var statePath = Field<string>("fileStatePath");
                    var v1 = JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, Diagram = Key(), Annotations = new { Marked = new[] { gray }, GrayRoots = Array.Empty<string>() } });
                    Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
                    File.WriteAllBytes(statePath, v1);
                    Call("ImportAnnotationsFromFile", Key(), statePath);
                    Check(Roots().Marked.Count == 0, "v1 import is ignored");
                    Edit(mark, "mark");
                    Edit(gray, "gray");
                    Check(File.ReadAllBytes(statePath).SequenceEqual(v1), "v1 bytes are left untouched");
                    var stored = new AnnotationStateStore(statePath).Read()!;
                    Check(stored.Originals.Count == 0 && stored.Diagrams.Values.Any(d => d.Marked.Contains(mark) && d.GrayRoots.Contains(gray)),
                        "v2 saves both roots without archiving v1");
                }
            }
            else
                await Program.Wait(() => !Field<bool>("busy") && !Field<bool>("restoringProjectSearch")
                    && Path.GetFileName(Field<ProjectFile?>("currentFile")?.Path) == files[2]
                    && Field<MethodEntry?>("method")?.Name == "review", "actual project startup restores Razor function");

            // A→B→C→A in the writer; visit all three saved files again in distinct reader.
            for (var i = 0; i < files.Length; i++)
            {
                await Open(i);
                var (first, second) = Nodes(i);
                await Program.Wait(() => Roots().Marked.SetEquals([first]) && Roots().GrayRoots.SetEquals([second])
                    && Field<bool>("rendered") && Painted(first, true) && Painted(second, false),
                    "restored exact roots and source colors in " + files[i]);
                Console.WriteLine($"PASS current annotation {(save ? "switch" : "restart")} {files[i]}, PID {Environment.ProcessId}.");
            }
            if (!save)
            {
                await Open(0);
                var (mark, gray) = Nodes(0);
                await Program.Wait(() => Roots().Marked.SetEquals([mark]) && Roots().GrayRoots.SetEquals([gray]), "restore C# before export");
                var key = Key();
                var export = Path.Combine(output, "current-export.json");
                Call("ExportAnnotationsToFile", key, export);
                Edit(mark, "clear");
                var store = new AnnotationStateStore(Field<string>("fileStatePath"));
                var before = store.Read()!;
                Call("ImportAnnotationsFromFile", key, export);
                var status = Field<TextBlock>("StatusText");
                await Program.Wait(() => status.Text.StartsWith("注釈の読込結果", StringComparison.Ordinal),
                    "commit the current-format import");
                var committed = store.Read()!;
                Check(committed.Revision > before.Revision && committed.Originals.Count == before.Originals.Count + 1,
                    "the export was actually committed");
                Check(Roots().Marked.Count == 0 && Roots().GrayRoots.SetEquals([gray]), "import cannot resurrect the cleared mark");
                await Open(1);
                await Open(0);
                await Program.Wait(() => Roots().Marked.Count == 0 && Roots().GrayRoots.SetEquals([gray])
                    && !Painted(mark, true) && Painted(gray, false), "cleared root stays absent after a file round trip");
                Console.WriteLine("PASS current import does not resurrect a cleared mark.");
            }
        }
        finally { window.Close(); }

        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, members)!.GetValue(window)!;
        object? Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, members)!.Invoke(window, args);
        string Key() => (string)typeof(MainWindow).GetProperty("AnnotationKey", members)!.GetValue(window)!;
        NodeAnnotations Roots() => Field<Dictionary<string, NodeAnnotations>>("annotationHistory").GetValueOrDefault(Key()) ?? new();
        void Edit(string id, string action)
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { id, action }));
            Call("ChangeAnnotation", json.RootElement);
        }
        bool Painted(string id, bool marked)
        {
            var source = Field<FlowDiagram>("diagram").Nodes.Single(node => node.Id == id).Source!;
            var colorizer = Field<object>("editorAnnotations");
            var ranges = (IEnumerable)colorizer.GetType().GetField("ranges", members)!.GetValue(colorizer)!;
            return ranges.Cast<object>().Any(range =>
            {
                var type = range.GetType();
                var offset = (int)type.GetProperty("StartOffset")!.GetValue(range)!;
                var length = (int)type.GetProperty("Length")!.GetValue(range)!;
                return offset <= source.Offset && offset + length >= source.Offset + source.Length
                    && (bool)type.GetProperty("Marked")!.GetValue(range)! == marked;
            });
        }
        (string First, string Second) Nodes(int i)
        {
            var nodes = Field<FlowDiagram>("diagram").Nodes;
            return (nodes.Single(n => n.Kind == NodeKind.Call && n.Label.Contains(i == 2 ? "first(" : "First(")).Id,
                nodes.Single(n => n.Kind == NodeKind.Call && n.Label.Contains(i == 2 ? "second(" : "Second(")).Id);
        }
        async Task Open(int i)
        {
            var file = Field<ProjectSession>("project").Files.Single(f => Path.GetFileName(f.Path) == files[i]);
            Field<ListBox>("FilesBox").SelectedItem = file;
            await Program.Wait(() => !Field<bool>("busy") && Field<ProjectFile?>("currentFile") == file, "open " + files[i]);
            var name = i switch { 0 => "Review", 1 => "OnGet", _ => "review" };
            var methods = Field<ListBox>("MethodsBox");
            methods.SelectedItem = methods.Items.Cast<MethodEntry>().Single(m => m.Name == name);
            await Program.Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method")?.Name == name,
                "open function " + name);
        }
        static void Check(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
    }
}
