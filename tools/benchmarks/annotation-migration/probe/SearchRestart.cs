using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Search;
using Microsoft.Web.WebView2.Wpf;

internal static class SearchRestart
{
    internal static async Task RunAsync(string stage, string input, string output, string seeds)
    {
        var save = stage == "search-save";
        var invalidRegex = stage == "search-invalid-regex";
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var profile = Path.Combine(output, "profile");
        var state = Path.Combine(profile, "last-project.json");
        if (!save)
        {
            File.Copy(Path.Combine(seeds, "profile", "last-project.json"), state);
            Program.CopyStateFiles(Path.Combine(seeds, "profile", "file-states", "v2"), Path.Combine(profile, "file-states", "v2"));
            if (invalidRegex)
            {
                var settings = JsonNode.Parse(File.ReadAllText(state))!;
                var savedSourceSearch = settings["Search"]!["Source"]!;
                savedSourceSearch["UseRegex"] = true;
                savedSourceSearch["Query"] = "[";
                File.WriteAllText(state, settings.ToJsonString());
            }
        }
        var fixture = Path.Combine(save ? output : seeds, "search-fixture");
        var project = Path.Combine(fixture, "Synthetic.csproj");
        if (save)
        {
            Directory.CreateDirectory(fixture);
            foreach (var name in new[] { "Synthetic.csproj", "NuGet.Config", "global.json" })
                File.Copy(Path.Combine(input, name), Path.Combine(fixture, name));
            File.WriteAllText(Path.Combine(fixture, "A.cshtml"), """
                @page
                <script>
                function checkOne() {}
                function checkTwo() {}
                function review() {
                    checkOne();
                    checkTwo();
                }
                </script>
                """);
            File.WriteAllText(Path.Combine(fixture, "B.cshtml"), "<p>Other file</p>");
        }

        var window = new MainWindow { Width = 1200, Height = 850, ShowActivated = false, ShowInTaskbar = false };
        string? methodKey = null;
        window.Show();
        try
        {
            if (save)
            {
                await (Task)typeof(MainWindow).GetMethod("ChangeProjectAsync", members)!.Invoke(window,
                    [project, new ProjectOptions("Release", "net9.0"), null, false, false])!;
                var file = Field<ListBox>("FilesBox").Items.Cast<ProjectFile>().Single(f => Path.GetFileName(f.Path) == "A.cshtml");
                Field<ListBox>("FilesBox").SelectedItem = file;
                await Program.Wait(() => !Field<bool>("busy") && Field<ProjectFile?>("currentFile") == file, "open A");
                var review = Field<ListBox>("MethodsBox").Items.Cast<MethodEntry>().Single(e => e.Name == "review");
                Field<ListBox>("MethodsBox").SelectedItem = review;
            }
            await Program.Wait(() => Field<MethodEntry?>("method")?.Name == "review" && Field<bool>("rendered"),
                "open saved review diagram in WebView2");
            var search = Field<SearchPanel>("sourceSearch");
            var web = Field<WebView2CompositionControl>("Web").CoreWebView2;
            Console.WriteLine($"WebView2 {web.Environment.BrowserVersionString}, .NET {Environment.Version}, OS {Environment.OSVersion.VersionString}");
            if (save)
            {
                methodKey = FileViewState.Key(Field<MethodEntry>("method").Signature);
                // These filter terms deliberately hide the active file and method.
                Field<TextBox>("FileFilter").Text = "B.cshtml";
                Field<TextBox>("Filter").Text = "checkOne";
                search.MatchCase = true;
                search.SearchPattern = "checkTwo";
                search.Open();
                await web.ExecuteScriptAsync("""
                    window.dispatchEvent(new KeyboardEvent("keydown", {key: "f", ctrlKey: true}));
                    const input = document.querySelector("#preview-search input");
                    input.value = "checkTwo";
                    input.dispatchEvent(new Event("input", {bubbles: true}));
                    """).WaitAsync(TimeSpan.FromSeconds(10));
                await Program.Wait(() => Field<string?>("diagramSearch") == "checkTwo", "save real diagram query");
            }
            else
            {
                Check(Path.GetFileName(Field<ProjectFile?>("currentFile")?.Path) == "A.cshtml", "saved file opened despite filter");
                Check(Field<TextBox>("FileFilter").Text == "B.cshtml" &&
                    Field<ListBox>("FilesBox").Items.Cast<ProjectFile>().Single().Path.EndsWith("B.cshtml"), "file filter restored");
                Check(Field<TextBox>("Filter").Text == "checkOne" &&
                    Field<ListBox>("MethodsBox").Items.Cast<MethodEntry>().Single().Name == "checkOne", "method filter restored");
                if (invalidRegex)
                    Check(search.IsClosed && !search.UseRegex && search.SearchPattern.Length == 0, "invalid regex is discarded");
                else
                {
                    Check(!search.IsClosed && search.MatchCase && search.SearchPattern == "checkTwo", "AvalonEdit search restored");
                    var editor = Field<TextEditor>("Editor");
                    editor.TextArea.Caret.Offset = 0;
                    search.FindNext();
                    Check(editor.SelectedText == "checkTwo", "AvalonEdit selects a fresh source match");
                }
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (true)
                {
                    var snapshot = await web.ExecuteScriptAsync("""
                        (() => {
                          const panel = document.querySelector("#preview-search");
                          return {
                            open: !panel.hidden,
                            query: panel.querySelector("input").value,
                            matches: [...document.querySelectorAll("#graph [data-flow-id].search-match")]
                              .map(n => (n.querySelector("text")?.textContent
                                ?? n.querySelector(".nodeLabel")?.textContent
                                ?? n.getAttribute("aria-label"))?.trim())
                          };
                        })()
                        """).WaitAsync(TimeSpan.FromSeconds(5));
                    using var result = JsonDocument.Parse(snapshot);
                    var value = result.RootElement;
                    if (value.GetProperty("open").GetBoolean() && value.GetProperty("query").GetString() == "checkTwo"
                        && value.GetProperty("matches").EnumerateArray().Select(m => m.GetString()).SequenceEqual(["checkTwo()"]))
                    {
                        Console.WriteLine("Restored WebView2 SVG search: " + snapshot);
                        break;
                    }
                    if (DateTime.UtcNow >= deadline)
                        throw new InvalidDataException("WebView2 did not rebuild the expected search result: " + snapshot);
                    await Task.Delay(25);
                }
            }
        }
        finally { window.Close(); }

        if (save)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(state));
            Check(json.RootElement.GetProperty("Search").GetProperty("Diagram").GetString() == "checkTwo",
                "close committed the actual query to disk");
            var committed = Directory.GetFiles(Path.Combine(profile, "file-states", "v2"), "*.json").Single();
            var fileState = JsonSerializer.Deserialize<PersistedAnnotationState>(File.ReadAllText(committed));
            Check(methodKey is not null && fileState?.View?.Method == methodKey, "close committed the selected method to v2");
        }
        Console.WriteLine($"PASS process {Environment.ProcessId}: search restart {stage}.");

        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, members)!.GetValue(window)!;
        static void Check(bool condition, string name) { if (!condition) throw new InvalidDataException(name); }
    }
}
