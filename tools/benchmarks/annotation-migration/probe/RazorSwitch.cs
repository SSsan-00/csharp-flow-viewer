using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;

internal static class RazorSwitch
{
    internal static async Task RunAsync(string input, string output, bool overview, string? baselineStage = null, string? seeds = null)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const string source = """
            @page
            <button onclick="firstCheck()">First</button>
            <button onclick="secondCheck()">Second</button>
            <script>
            function firstCheck() {}
            function secondCheck() {}
            function review() {
                firstCheck();
                secondCheck();
            }
            </script>
            """;
        var reopen = baselineStage == "razor-baseline-reopen";
        var evict = baselineStage == "razor-baseline-eviction";
        var fixture = Path.Combine(reopen ? seeds! : output, "fixture");
        if (reopen)
        {
            var saved = Path.Combine(seeds!, "profile", "file-states");
            foreach (var path in Directory.EnumerateFiles(saved, "*", SearchOption.AllDirectories))
            {
                var copy = Path.Combine(output, "profile", "file-states", Path.GetRelativePath(saved, path));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(path, copy);
            }
        }
        else
        {
            Directory.CreateDirectory(fixture);
            foreach (var name in new[] { "Synthetic.csproj", "NuGet.Config", "global.json" })
                File.Copy(Path.Combine(input, name), Path.Combine(fixture, name));
            File.WriteAllText(Path.Combine(fixture, "A.cshtml"), source);
            File.WriteAllText(Path.Combine(fixture, "B.cshtml"), source);
            if (evict)
            {
                // Unique graph owners with a real call that can be marked.
                var declarations = Enumerable.Range(1, 1024).Select(i =>
                    $"function fill{i}() {{ firstCheck(); }}");
                File.WriteAllText(Path.Combine(fixture, "Fill.cshtml"),
                    source.Replace("</script>", string.Join("\n", declarations) + "\n</script>"));
            }
        }
        var type = typeof(MainWindow);
        var window = new MainWindow();
        foreach (var startup in new[] { "StartPreview", "RestoreProject" })
            window.Loaded -= (RoutedEventHandler)type.GetMethod(startup, members)!.CreateDelegate(typeof(RoutedEventHandler), window);
        type.GetField("previewUnavailable", members)!.SetValue(window, true);
        window.Show();
        try
        {
            await (Task)Call("ChangeProjectAsync", Path.Combine(fixture, "Synthetic.csproj"),
                new ProjectOptions("Release", "net9.0"), null, false, false)!;

            await Open("A.cshtml");
            var graph = Field<FlowDiagram>("diagram");
            Check(graph.IsPartial == overview && !graph.IncompleteAnnotationEvidence &&
                graph.Notices.Any(n => n.Contains("@model", StringComparison.Ordinal)), "expected Razor view and PageModel diagnostic");
            var first = graph.Nodes.Single(n => n.Label == (overview ? "onclick → firstCheck()" : "firstCheck()"));
            var second = graph.Nodes.Single(n => n.Label == (overview ? "onclick → secondCheck()" : "secondCheck()"));
            if (reopen)
            {
                Check(Roots().Marked.Count == 0 && Roots().GrayRoots.Count == 0 && Paint().Length == 0,
                    "the baseline restarted process must not restore the old incomplete roots");
                var opened = Field<object>("annotationFiles");
                var state = (PersistedAnnotationState)opened.GetType().GetProperty("State")!.GetValue(opened)!;
                Check(state.Diagrams.Values.Any(record => record.Marked.Length > 0 && record.GrayRoots.Length > 0),
                    "baseline must retain the previous explicit mark and gray evidence");
                Console.WriteLine($"PASS baseline restart observation: {Environment.ProcessId}, {state.Diagrams.Count} saved records, roots held.");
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
            if (baselineStage == "razor-baseline-save")
            {
                Console.WriteLine($"PASS baseline save: {Environment.ProcessId}, both explicit roots and source ranges displayed.");
                return;
            }
            if (evict)
            {
                var targetKey = (string)ProofEntries().Keys.Cast<object>().Single();
                await Open("Fill.cshtml");
                var methods = Field<ListBox>("MethodsBox");
                var targets = methods.Items.Cast<MethodEntry>()
                    .Where(e => e.Name.StartsWith("fill", StringComparison.Ordinal)).ToArray();
                Check(targets.Length == 1024, "expected 1024 independent editing targets");
                var savedIds = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < targets.Length; i++)
                {
                    var target = targets[i];
                    methods.SelectedItem = target;
                    await Program.Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method") == target, target.Name);
                    var call = Field<FlowDiagram>("diagram").Nodes.Single(n => n.Label == "firstCheck()");
                    Edit(call.Id, "mark");
                    Check(Roots().Marked.SetEquals([call.Id]), "edit was applied to " + target.Name);
                    Check(SavedState().ActiveDiagram is { } savedId && savedIds.Add(savedId)
                        && SavedState().Diagrams[savedId].Marked.Length == 1, "distinct committed record: " + target.Name);
                    Check(ProofCount() == Math.Min(i + 2, 1024), "real edit committed one independent proof: " + target.Name);
                    if (i == targets.Length - 2)
                        Check(ProofContains(targetKey), "target remains when cache reaches its exact capacity");
                }
                Check(ProofCount() == 1024 && !ProofContains(targetKey), "the 1025th real edit evicted the original proof");
                await Open("A.cshtml");
                Check(Roots().Marked.Count == 0 && Roots().GrayRoots.Count == 0 && Paint().Length == 0,
                    "an evicted proof causes the baseline to hold the persisted marks even within one session");
                Check(SavedState().Diagrams.TryGetValue(targetKey, out var held)
                    && held.Marked.Length == 1 && held.GrayRoots.Length == 1, "eviction kept the original committed roots");
                await Open("Fill.cshtml");
                Field<ListBox>("MethodsBox").SelectedItem = targets[^1];
                await Program.Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method")?.Name == targets[^1].Name,
                    "reopen recently edited control");
                Check(Roots().Marked.Count == 1, "recently edited control still restores");
                Console.WriteLine("PASS baseline eviction observation: 1025 real annotation edits; newest 1024 proofs retained, oldest roots held.");
                return;

                IDictionary ProofEntries()
                {
                    var table = type.GetField("razorEditProofs", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                    var args = new object?[] { Field<ProjectSession>("project"), null };
                    Check((bool)table.GetType().GetMethod("TryGetValue")!.Invoke(table, args)!, "project proof cache exists");
                    return (IDictionary)args[1]!.GetType().GetField("entries", members)!.GetValue(args[1])!;
                }
                bool ProofContains(string key) => ProofEntries().Contains(key);
                int ProofCount() => ProofEntries().Count;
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
                // A project reload ends the editing session. The incomplete record is still
                // stored, but the exact-session permission must not leak into the new project.
                await (Task)Call("ChangeProjectAsync", Path.Combine(fixture, "Synthetic.csproj"),
                    new ProjectOptions("Release", "net9.0"), null, false, false)!;
                await Open("A.cshtml");
                Check(Roots().Marked.Count == 0 && Roots().GrayRoots.Count == 0 && Paint().Length == 0,
                    "a new project session does not auto-restore incomplete roots");
            }
            Console.WriteLine($"PASS Razor {(overview ? "page overview" : "browser function")} A→B→A: isolated roots, source paint, counts, and durable clear.");
        }
        finally { window.Close(); }

        T Field<T>(string name) => (T)type.GetField(name, members)!.GetValue(window)!;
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
        PersistedAnnotationState SavedState() => (PersistedAnnotationState)Field<object>("annotationFiles").GetType()
            .GetProperty("State")!.GetValue(Field<object>("annotationFiles"))!;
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
