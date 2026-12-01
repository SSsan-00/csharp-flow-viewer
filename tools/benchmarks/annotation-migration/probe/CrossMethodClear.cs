using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;
using ICSharpCode.AvalonEdit;

internal static class CrossMethodClear
{
    internal static async Task RunAsync(string stage, string input, string output, string seeds, string commit)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var old = stage == "old-cross-export";
        var reopen = stage == "candidate-cross-reopen";
        var window = new MainWindow();
        var type = typeof(MainWindow);
        var product = type.Assembly.Location;
        if (FileVersionInfo.GetVersionInfo(product).ProductVersion?.EndsWith(commit, StringComparison.Ordinal) != true)
            throw new InvalidDataException("Unexpected desktop product " + product);
        foreach (var startup in new[] { "StartPreview", "RestoreProject" })
            window.Loaded -= (RoutedEventHandler)type.GetMethod(startup, members)!.CreateDelegate(typeof(RoutedEventHandler), window);
        type.GetField("previewUnavailable", members)!.SetValue(window, true);
        window.Width = 1100;
        window.Height = 850;
        window.Show();
        var records = new List<object>();
        var export = Path.Combine(output, "B.v1.json");
        var projectPath = Path.Combine(input, "Synthetic.csproj");
        try
        {
            if (reopen)
            {
                var before = Path.Combine(seeds, "profile", "file-states", "v2");
                var after = Path.Combine(output, "profile", "file-states", "v2");
                ClearRestart.CopyV2(before, after);
            }
            if (!old)
            {
                File.Copy(Path.Combine(seeds, "B.v1.json"), export);
                File.Copy(Path.Combine(seeds, "B.v1.json.v1-proof.json"), export + ".v1-proof.json");
            }
            await (Task)Call("ChangeProjectAsync", projectPath, new ProjectOptions("Release", "net9.0"), null, false, false)!;
            var project = Field<ProjectSession>("project");
            var file = project.Files.Single(f => f.Path == Path.Combine(input, "ReviewFile.cs"));
            Field<ListBox>("FilesBox").SelectedItem = file;
            await Until(() => !Field<bool>("busy") && Field<ProjectFile?>("currentFile") == file, "open project file");
            var editor = Field<TextEditor>("Editor");
            var text = File.ReadAllText(file.Path);
            var statePath = (string)Call("GetFileStatePath", file)!;
            var history = Field<Dictionary<string, NodeAnnotations>>("annotationHistory");
            var status = Field<TextBlock>("StatusText");
            var fileLabel = Field<TextBlock>("SourceReviewLabel");
            var diagramLabel = old ? new TextBlock() : Field<TextBlock>("DiagramReviewLabel");
            var methods = Field<ListBox>("MethodsBox");
            if (old)
            {
                await Select("B");
                Change("MarkB", "mark");
                Change("GrayB", "gray");
                var b = Field<MethodEntry>("method");
                var oldKey = Key();
                var raw = Path.Combine(output, "B.file-state.json");
                File.Copy(statePath, raw);
                // Exercise the old product file-state writer above. Reuse the historical export DTO and its exact
                // serialization options after the picker, so Windows shell history is outside the fixture.
                var dto = type.GetNestedType("AnnotationFile", BindingFlags.NonPublic)!;
                var original = Activator.CreateInstance(dto, 1, oldKey, history[oldKey])!;
                File.WriteAllText(export, JsonSerializer.Serialize(original, dto, new JsonSerializerOptions { WriteIndented = true }));
                LegacyProof.Capture(export, Digest(export), commit, oldKey, projectPath, project, file, b,
                    Field<SourceFile>("source"), null, null, Field<CallExclusions>("excludedCalls"));
                records.Add(new { oldKey, mermaid = Field<string>("mermaid"), marked = Id("MarkB"), gray = Id("GrayB"),
                    fileStateSha256 = Digest(raw) });
            }
            else if (!reopen)
            {
                await Select("A");
                Change("KeepA", "mark");
                await Select("B");
                using var legacy = JsonDocument.Parse(File.ReadAllBytes(export));
                if (legacy.RootElement.GetProperty("Diagram").GetString() == Key())
                    throw new InvalidDataException("B must cross the pre-63 diagram change.");
                await Import(export);
                var bRoots = history.GetValueOrDefault(Key()) ?? new();
                if (!bRoots.Marked.SetEquals([Id("MarkB")]) || !bRoots.GrayRoots.SetEquals([Id("GrayB")]))
                    throw new InvalidDataException($"Did not migrate both B roots: [{string.Join(',', bRoots.Marked)}]"
                        + $" / [{string.Join(',', bRoots.GrayRoots)}], {status.Text}");
                await Snapshot("both B roots migrated", "B", 3, 2, true);
                Change("MarkB", "clear");
                Change("GrayB", "clear");
                await Snapshot("both B roots cleared", "B", 1, 0, false);
                await Select("A");
                await Snapshot("A selected before shutdown", "A", 1, 1, false);
                Call("SaveFileState");
            }
            else
            {
                // The file picker above is the first and only selection so far. A must be restored by the application.
                await Until(() => !Field<bool>("busy") && Field<MethodEntry?>("method")?.Name == "A", "restore A");
                await Snapshot("background B before its diagram opens", "A", 1, 1, false);
                await Select("B");
                await Snapshot("first open of B", "B", 1, 0, false);
                var renamed = Path.Combine(output, "renamed-review.json");
                File.Copy(export, renamed);
                if (Digest(renamed) != Digest(export)) throw new InvalidDataException("Changed export bytes.");
                await Import(renamed);
                await Snapshot("renamed identical B import", "B", 1, 0, false);
                var roots = history.GetValueOrDefault(Key()) ?? new();
                if (roots.Marked.Count != 0 || roots.GrayRoots.Count != 0)
                    throw new InvalidDataException("Reimport revived explicit B roots.");
                await Select("A");
                await Snapshot("A positive control after B import", "A", 1, 1, false);
                records.Add(new { renamedSha256 = Digest(renamed), adjacentRenamedProof = File.Exists(renamed + ".v1-proof.json") });
            }
            File.WriteAllText(Path.Combine(output, "observed.json"), JsonSerializer.Serialize(new
            {
                stage, commit, productSha256 = Digest(product), inputSha256 = Digest(file.Path),
                products = new[] { type.Assembly, typeof(ProjectSession).Assembly, typeof(NodeAnnotations).Assembly,
                    typeof(Flow.Mermaid.MermaidWriter).Assembly }.Select(assembly => new
                    { name = Path.GetFileName(assembly.Location), sha256 = Digest(assembly.Location),
                      version = FileVersionInfo.GetVersionInfo(assembly.Location).ProductVersion }),
                probeSha256 = Digest(typeof(CrossMethodClear).Assembly.Location), runtime = Environment.Version.ToString(),
                exportSha256 = Digest(export), proofSha256 = Digest(export + ".v1-proof.json"),
                sites = new[] { "KeepA", "MarkB", "GrayB" }.Select(name => new { name, offset = Offset(name), length = name.Length + 2 }), records
            }, new JsonSerializerOptions { WriteIndented = true }));

            string Key() => (string)type.GetProperty("AnnotationKey", members)!.GetValue(window)!;
            int Offset(string name) => text.IndexOf(name + "();", StringComparison.Ordinal);
            string Id(string name) => Field<FlowDiagram>("diagram").Nodes.Single(n => n.Kind == NodeKind.Call
                && n.Source?.Offset == Offset(name) && n.Source.Length == name.Length + 2).Id;
            void Change(string name, string action) =>
                Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id = Id(name), action }));
            async Task Select(string name)
            {
                var entry = methods.Items.Cast<MethodEntry>().Single(e => e.Name == name);
                methods.SelectedItem = entry;
                await Until(() => Field<MethodEntry?>("method") == entry && !Field<bool>("busy"), "select " + name);
            }
            async Task Import(string path)
            {
                status.Text = "";
                Call("ImportAnnotationsFromFile", Key(), path);
                await Until(() => status.Text.StartsWith("注釈の読込結果", StringComparison.Ordinal), "import " + path);
            }
            async Task Snapshot(string label, string active, int fileCount, int localCount, bool bColored)
            {
                var fileExpected = $"確認済み {fileCount}/3";
                var diagramExpected = $"確認済み {localCount}/{(active == "A" ? 1 : 2)}";
                var review = Field<object>("sourceReview");
                await Until(() =>
                {
                    var work = review.GetType().GetProperty("Snapshot")!.GetValue(review);
                    return work is not null && !(bool)review.GetType().GetProperty("Updating")!.GetValue(review)!
                        && (long)work.GetType().GetProperty("Revision")!.GetValue(work)! == Field<long>("annotationRevision")
                        && ((Task)work.GetType().GetProperty("Task")!.GetValue(work)!).IsCompletedSuccessfully
                        && fileLabel.Text.StartsWith(fileExpected, StringComparison.Ordinal) && diagramLabel.Text == diagramExpected;
                }, label + " completed same-revision counters");
                await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var entries = (System.Collections.IDictionary)review.GetType().GetProperty("Entries")!.GetValue(review)!;
                var bEntry = methods.Items.Cast<MethodEntry>().Single(e => e.Name == "B");
                var cachedB = entries[bEntry.Id] ?? throw new InvalidDataException("B missing in the background entry index.");
                var sites = cachedB.GetType().GetProperty("Sites")!.GetValue(cachedB)!;
                var bReviewed = ((System.Collections.IDictionary)sites.GetType().GetProperty("Reviewed")!.GetValue(sites)!).Count;
                var bTotal = (int)sites.GetType().GetProperty("Total")!.GetValue(sites)!;
                if (bReviewed != (bColored ? 2 : 0) || bTotal != 2)
                    throw new InvalidDataException($"{label}: background B has {bReviewed}/{bTotal}.");
                var view = editor.TextArea.TextView;
                view.Redraw();
                editor.UpdateLayout();
                view.EnsureVisualLines();
                var colors = new Dictionary<string, string?>();
                foreach (var name in new[] { "KeepA", "MarkB", "GrayB" })
                {
                    var offset = Offset(name);
                    var line = view.GetVisualLine(editor.Document.GetLineByOffset(offset).LineNumber)
                        ?? throw new InvalidDataException("Source line outside the AvalonEdit viewport: " + name);
                    for (var i = 0; i < name.Length + 2; i++)
                    {
                        var column = line.GetVisualColumn(offset + i - line.FirstDocumentLine.Offset);
                        var element = line.Elements.Single(e => e.VisualColumn <= column && column < e.VisualColumn + e.VisualLength);
                        var brush = (element.TextRunProperties.BackgroundBrush as SolidColorBrush)?.Color.ToString();
                        if (i == 0) colors[name] = brush;
                        bool mark = brush is "#FF60471A" or "#FFFFE5A1", gray = brush is "#FF454953" or "#FFD3D6DD";
                        if (mark != (name == "KeepA" || name == "MarkB" && bColored) || gray != (name == "GrayB" && bColored))
                            throw new InvalidDataException($"{label}: {name}@{offset + i} actual AvalonEdit background {brush ?? "none"}");
                    }
                }
                var roots = history.GetValueOrDefault(Key()) ?? new();
                records.Add(new { label, active = Field<MethodEntry>("method").Name, key = Key(),
                    explicitMarks = roots.Marked.ToArray(), explicitGray = roots.GrayRoots.ToArray(),
                    file = fileLabel.Text, diagram = diagramLabel.Text, backgroundB = $"{bReviewed}/{bTotal}", sourceColors = colors });
                Console.WriteLine($"PASS {label}: {fileLabel.Text}; {diagramLabel.Text}; {JsonSerializer.Serialize(colors)}");
            }
            async Task Until(Func<bool> predicate, string operation)
            {
                var timer = Stopwatch.StartNew();
                while (!predicate())
                {
                    if (timer.Elapsed > TimeSpan.FromSeconds(65))
                        throw new TimeoutException(operation + " / " + Field<TextBlock>("StatusText").Text
                            + " / " + Field<TextBlock>("SourceReviewLabel").Text);
                    await Task.Delay(15);
                }
            }
        }
        finally { window.Close(); }
        T Field<T>(string name) => (T)type.GetField(name, members)!.GetValue(window)!;
        object? Call(string name, params object?[] args) => type.GetMethod(name, members)!.Invoke(window, args);
    }

    private static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
