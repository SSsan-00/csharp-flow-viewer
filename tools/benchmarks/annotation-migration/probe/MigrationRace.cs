using System.Collections;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;
using ICSharpCode.AvalonEdit;

internal static class MigrationRace
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // Hold a real producer after it computed the old result and before the UI dispatcher can publish it.
    internal sealed class PublicationBarrier : EventListener
    {
        public readonly TaskCompletionSource Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int EntryId { get; set; } = int.MinValue;
        private int attempts;
        public int Attempts => Volatile.Read(ref attempts);

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "CSharpFlowViewer-Performance")
                EnableEvents(source, EventLevel.Informational, EventKeywords.All);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventId == 2 && e.Payload is ["annotation-migration-before-publish", int id]
                && id == EntryId)
            {
                Interlocked.Increment(ref attempts);
                if (Held.TrySetResult()) Release.Task.Wait(TimeSpan.FromSeconds(90));
            }
        }
    }

    public static async Task RunAsync(string scenario, string input, string seeds, string output, string expectedCommit)
    {
        var type = typeof(MainWindow);
        var version = type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (expectedCommit.Length != 40 || version?.EndsWith(expectedCommit, StringComparison.OrdinalIgnoreCase) != true)
            throw new InvalidDataException($"Expected desktop {expectedCommit}, loaded {version}.");
        var window = new MainWindow();
        T Field<T>(string field) => (T)type.GetField(field, Members)!.GetValue(window)!;
        object? Call(string name, params object?[] args) => type.GetMethod(name, Members)!.Invoke(window, args);
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidDataException($"{scenario}: {message}");
        }
        async Task Wait(Func<bool> ready, string operation)
        {
            var timer = Stopwatch.StartNew();
            while (!ready() && timer.Elapsed < TimeSpan.FromSeconds(75)) await Task.Delay(15);
            Check(ready(), operation + " / " + Field<TextBlock>("StatusText").Text);
        }
        var closed = false;
        using var gate = new PublicationBarrier();
        try
        {
            type.GetField("previewUnavailable", Members)!.SetValue(window, true);
            var projectPath = Path.Combine(input, "Synthetic.csproj");
            await (Task)Call("ChangeProjectAsync", projectPath, new ProjectOptions("Release", "net9.0"), null, false, false)!;
            var project = Field<ProjectSession>("project");
            var a = project.Files.Single(f => Path.GetFileName(f.Path) == "Changed.js");
            var b = project.Files.Single(f => Path.GetFileName(f.Path) == "Control.js");
            var statePath = (string)Call("GetFileStatePath", a)!;
            var historical = Path.Combine(seeds, "wwwroot_Changed.js.json");
            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            File.Copy(historical, statePath);
            File.Copy(historical + ".v1-proof.json", statePath + ".v1-proof.json");
            gate.EntryId = (await project.ReadJavaScriptAsync(a, CancellationToken.None)).Entries.Single(e => e.Name == "Review").Id;
            var files = Field<ListBox>("FilesBox");
            files.SelectedItem = a;
            await gate.Held.Task.WaitAsync(TimeSpan.FromSeconds(75));
            await Wait(() => Field<MethodEntry?>("method")?.Id == gate.EntryId && !Field<bool>("busy"), "open while publication held");
            var review = Field<object>("sourceReview");
            var pending = (IDictionary)review.GetType().GetProperty("Pending")!.GetValue(review)!;
            var producer = (Task)pending[gate.EntryId]!;
            Check(!producer.IsCompleted, "entry producer must still be pending");
            var graph = Field<FlowDiagram>("diagram");
            var audit = graph.Nodes.Single(n => n.Kind == NodeKind.Call);
            var start = graph.Nodes.Single(n => n.Kind == NodeKind.Start);
            var key = (string)type.GetProperty("AnnotationKey", Members)!.GetValue(window)!;
            var editor = Field<TextEditor>("Editor");
            switch (scenario)
            {
                case "mark": case "gray": case "clear":
                    Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id = audit.Id, action = scenario }));
                    break;
                case "clear-all":
                    Call("MaterializeActiveAnnotations");
                    Call("ClearConfirmedAnnotations", key, false);
                    break;
                case "import":
                    var import = Path.Combine(output, "other-root.json");
                    File.WriteAllText(import, JsonSerializer.Serialize(new { Version = 1, Diagram = key, Annotations = new NodeAnnotations { Marked = [start.Id] } }));
                    Call("ImportAnnotationsFromFile", key, import);
                    break;
                case "caret": editor.Select(1, 0); break;
                case "selection": Call("SelectNode", start, false); break;
                case "switch":
                    files.SelectedItem = b;
                    await Wait(() => Field<ProjectFile?>("currentFile") == b && !Field<bool>("busy"), "switch to B");
                    files.SelectedItem = a;
                    await Wait(() => Field<ProjectFile?>("currentFile") == a && !Field<bool>("busy"), "return to A");
                    break;
                case "reload": case "settings":
                    await (Task)Call("ChangeProjectAsync", projectPath,
                        new ProjectOptions(scenario == "reload" ? "Release" : "Debug", "net9.0"), a.Path, false, scenario == "reload")!;
                    break;
                case "cancel":
                    Field<Button>("NextUnannotatedButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Field<Button>("CancelOperationButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    break;
                case "close": window.Close(); closed = true; break;
                default: throw new ArgumentException(scenario);
            }
            gate.Release.TrySetResult();
            await Wait(() => producer.IsCompleted, "obsolete producer released");
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => {}, DispatcherPriority.ApplicationIdle);
            if (!closed)
            {
                await Wait(() => !Field<bool>("busy") && Field<TextBlock>("SourceReviewLabel").Text.Contains('/'), "review recovered");
                var roots = Field<Dictionary<string, NodeAnnotations>>("annotationHistory").GetValueOrDefault(key) ?? new();
                if (scenario == "settings")
                    Check(roots.Marked.Count == 0 && roots.GrayRoots.Count == 0, "stale scope colored Debug view");
                else
                {
                    var expected = scenario switch { "gray" or "clear" or "clear-all" => new HashSet<string>(), "import" => [audit.Id, start.Id], _ => [audit.Id] };
                    Check(roots.Marked.SetEquals(expected), "stale publication lost/added an explicit mark");
                    Check(roots.GrayRoots.SetEquals(scenario == "gray" ? [audit.Id] : []), "stale publication lost/added a gray root");
                }
                if (scenario == "caret") Check(editor.SelectionStart == 1 && editor.SelectionLength == 0, "old projection moved caret");
                if (scenario == "selection") Check(Field<FlowNode?>("selectedNode")?.Id == start.Id, "old projection changed user selection");
            }
            var result = new { scenario, product = version,
                producer = producer.Status.ToString(), complete = true };
            File.WriteAllText(Path.Combine(output, "race.json"), JsonSerializer.Serialize(result));
            Console.WriteLine($"PASS {scenario} during pending migration");
        }
        finally { gate.Release.TrySetResult(); if (!closed) window.Close(); }
    }
}
