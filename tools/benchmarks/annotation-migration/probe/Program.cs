using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;
using ICSharpCode.AvalonEdit;

internal static class Program
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly string[] Files =
        ["Changed.cs", "Control.cs", "Pages/Changed.cshtml", "Pages/Control.cshtml", "wwwroot/Changed.js", "wwwroot/Control.js"];

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 5) throw new ArgumentException("<stage> <inputs> <fresh-output> <seeds-or-dash> <commit>");
            var output = Path.GetFullPath(args[2]);
            if (Directory.Exists(output)) throw new IOException("Use a fresh probe output directory: " + output);
            IsolatedViewer.Redirect(Path.Combine(output, "profile"));
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/csharp-flow-viewer;component/Styles.xaml")
            });
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var frame = new DispatcherFrame();
            var run = Observe(args[0], Path.GetFullPath(args[1]), output, args[3], args[4]);
            _ = run.ContinueWith(_ => dispatcher.BeginInvoke((Action)(() => frame.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            run.GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task Observe(string stage, string input, string output, string seeds, string commit)
    {
#if FIRST_DIAGRAM_BENCH
        if (stage == "first-diagram-cost")
        {
            await FirstDiagram.RunAsync(input, output, commit);
            return;
        }
#endif
        if (stage.StartsWith("razor-partial-cost-", StringComparison.Ordinal))
        {
            var parts = stage.Split('-');
            if (parts.Length != 5 || parts[3] is not ("save" or "held" or "restored")
                || !int.TryParse(parts[4], out var lines) || lines is not (150 or 5000))
                throw new ArgumentException("Choose razor-partial-cost-{save|held|restored}-{150|5000}.");
            await RazorSwitch.RunAsync(input, output, overview: true, stage, seeds, lines, commit);
            return;
        }
        if (stage is "razor-durable-save" or "razor-durable-reopen" or "razor-durable-no-proof"
            or "razor-durable-downgrade" or "razor-durable-reupgrade"
            or "razor-durable-clear" or "razor-durable-cleared-reopen" or "razor-durable-write-conflict"
            or "razor-durable-many-records" or "razor-durable-native" or "razor-durable-clear-tombstone" or "razor-durable-rebuild-hold"
            or "razor-durable-import-proof" or "razor-durable-publication-race" or "razor-durable-race-reopen"
            or "razor-durable-crash-attempt" or "razor-durable-crash-reopen"
            or "razor-unresolved-model-save" or "razor-unresolved-model-reopen" or "razor-unresolved-model-changed"
            or "razor-raw-values-save" or "razor-raw-values-reopen" or "razor-raw-values-changed")
        {
            await RazorSwitch.RunAsync(input, output, overview: true, stage, seeds);
            return;
        }
        if (stage is "razor-raw-values-function-save" or "razor-raw-values-function-reopen" or "razor-raw-values-function-changed"
            or "razor-raw-values-mixed-save" or "razor-raw-values-mixed-reopen" or "razor-raw-values-mixed-changed"
            or "razor-raw-values-mixed-requests-save" or "razor-raw-values-mixed-requests-reopen"
            or "razor-raw-values-mixed-requests-changed"
            or "razor-opaque-output-save" or "razor-opaque-output-reopen" or "razor-opaque-output-changed"
            or "razor-opaque-mixed-save" or "razor-opaque-mixed-reopen" or "razor-opaque-mixed-changed"
            or "razor-opaque-legacy-load-save" or "razor-opaque-legacy-load-reopen" or "razor-opaque-legacy-load-changed"
            or "razor-opaque-window-onload-save" or "razor-opaque-window-onload-reopen" or "razor-opaque-window-onload-changed"
            or "razor-opaque-onload-call-save" or "razor-opaque-onload-call-reopen" or "razor-opaque-onload-call-changed"
            or "razor-source-provenance-save" or "razor-source-provenance-reopen" or "razor-source-provenance-changed"
            or "razor-source-only-save" or "razor-source-only-reopen" or "razor-source-only-clear"
            or "razor-source-only-cleared" or "razor-source-only-changed-source")
        {
            await RazorSwitch.RunAsync(input, output, overview: false, stage, seeds);
            return;
        }
#if SAVED_REVIEW_DIAGRAM
        if (stage.StartsWith("review-snapshot-", StringComparison.Ordinal))
        {
            await SavedReviewRestart.RunAsync(stage["review-snapshot-".Length..], input, output, seeds);
            return;
        }
#endif
        if (stage is "current-annotations-save" or "current-annotations-reopen")
        {
            await CurrentAnnotationRestart.RunAsync(stage.EndsWith("-save", StringComparison.Ordinal), input, output, seeds);
            return;
        }
        if (stage is "search-save" or "search-reopen" or "search-invalid-regex")
        {
            await SearchRestart.RunAsync(stage, input, output, seeds);
            return;
        }
        if (stage is "razor-file-switch" or "razor-overview-switch" or "razor-call-return")
        {
            await RazorSwitch.RunAsync(input, output, overview: stage == "razor-overview-switch", stage);
            return;
        }
        if (stage == "candidate-projection-order")
        {
            await BoundProjectionOrder.RunAsync(input, output, seeds, commit);
            return;
        }
        if (stage.StartsWith("old-bound-", StringComparison.Ordinal) || stage.StartsWith("candidate-bound-", StringComparison.Ordinal))
        {
            await BoundConflict.RunAsync(stage, input, output, seeds, commit);
            return;
        }
        if (stage is "candidate-held-create" or "candidate-held-edit" or "candidate-held-reopen" or "candidate-held-repeat")
        {
            await HeldLifecycle.RunAsync(stage, input, output, seeds, commit);
            return;
        }
        if (stage is "old-cross-export" or "candidate-cross-clear" or "candidate-cross-reopen")
        {
            await CrossMethodClear.RunAsync(stage, input, output, seeds, commit);
            return;
        }
        var rollback = stage == "old-rollback";
        var hiddenSelection = stage is "old-hidden-save" or "candidate-hidden" or "candidate-native-hidden";
        var collision = stage is "old-collision-save" or "old-collision-reopen" or "candidate-collision";
        var scroll = stage is "old-scroll-save" or "baseline-scroll-reopen" or "candidate-scroll";
        stage = stage switch
        {
            "old-scroll-save" => "old-save",
            "baseline-scroll-reopen" => "baseline-reopen",
            "candidate-scroll" => "candidate-bare",
            "old-collision-save" => "old-save",
            "old-collision-reopen" => "old-reopen",
            "candidate-collision" => "candidate-proof",
            "old-hidden-save" => "old-save",
            "candidate-hidden" => "candidate-proof",
            "candidate-native-hidden" => "candidate-native-proof",
            "old-rollback" => "old-reopen",
            _ => stage
        };
        if (stage.StartsWith("candidate-race-", StringComparison.Ordinal))
        {
            await MigrationRace.RunAsync(stage["candidate-race-".Length..], input, seeds, output, commit);
            return;
        }
        var manual = stage == "candidate-manual";
        if (manual) stage = "candidate-bare";
        var native = stage is "candidate-native-proof" or "candidate-native-bare";
        var clearStage = stage is "candidate-clear" or "candidate-cleared-reopen";
        var bindingStage = stage is "candidate-binding-a" or "candidate-binding-b" or "candidate-binding-return";
        var firstUse = stage == "candidate-first-use";
        if (native) stage = stage.Replace("-native", "", StringComparison.Ordinal);
        var save = stage is "old-save" or "baseline-save";
        var old = stage.StartsWith("old-", StringComparison.Ordinal);
        if (!save && !clearStage && !bindingStage && !firstUse && stage is not ("old-reopen" or "baseline-reopen" or "candidate-exact" or "candidate-proof" or "candidate-bare"))
            throw new ArgumentException(stage);
        var windowType = typeof(MainWindow);
        var products = Directory.EnumerateFiles(AppContext.BaseDirectory, "Flow.*.dll")
            .Append(windowType.Assembly.Location).OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .Select(path => new { name = Path.GetFileName(path), version = FileVersionInfo.GetVersionInfo(path).ProductVersion,
                sha256 = FileHash(path) }).ToArray();
        if (products.Any(p => commit.Length != 40 || p.version?.EndsWith(commit, StringComparison.OrdinalIgnoreCase) != true))
            throw new InvalidDataException("Wrong product binaries for " + commit + ": " + JsonSerializer.Serialize(products));

        var projectFile = Path.Combine(input, "Synthetic.csproj");
        var window = new MainWindow();
        var observations = new List<object>();
        var stateDir = Directory.CreateDirectory(Path.Combine(output, "v1")).FullName;
        // Do not show a native preview or run automatic last-project restore during this file-state probe.
        if (native) await NativeRestoration.OpenAsync(window);
        else windowType.GetField("previewUnavailable", Members)!.SetValue(window, true);
        if (manual || scroll) ManualConfirmation.ShowOwner(window);
        try
        {
            await (Task)Call("ChangeProjectAsync", projectFile, new ProjectOptions("Release", "net9.0"), null, false, false)!;
            var project = Field<ProjectSession>("project") ?? throw new InvalidDataException(Field<TextBlock>("StatusText").Text);
            foreach (var relative in clearStage || bindingStage || rollback || firstUse ? new[] { "Control.cs" } : Files)
            {
                var changed = Path.GetFileNameWithoutExtension(relative) == "Changed";
                if ((hiddenSelection || collision) && !changed || scroll && relative != "Changed.cs") continue;
                var file = project.Files.Single(f => f.Path == Path.GetFullPath(relative, input));
                var tag = relative.Replace('/', '_');
                var original = Path.Combine(stateDir, tag + ".json");
                var statePath = (string)Call("GetFileStatePath", file)!;
                if (rollback || stage is "candidate-cleared-reopen" or "candidate-binding-b" or "candidate-binding-return")
                    ClearRestart.CopyCommittedState(seeds, statePath);
                if (!save)
                {
                    var sourceState = Path.Combine(seeds, tag + ".json");
                    Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
                    File.Copy(sourceState, statePath);
                    if (stage == "candidate-proof" || firstUse && File.Exists(sourceState + ".v1-proof.json"))
                        File.Copy(sourceState + ".v1-proof.json", statePath + ".v1-proof.json");
                }
                var files = Field<ListBox>("FilesBox");
                files.SelectedItem = file;
                await Wait(() => !Field<bool>("busy") && Field<ProjectFile?>("currentFile") == file, "open " + file.Label);
                var methods = Field<ListBox>("MethodsBox");
                var entry = methods.Items.Cast<MethodEntry>().Single(m => m.Name == "Review");
                if (save) methods.SelectedItem = entry;
                await Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method") == entry, "restore/select " + entry.Name);
                if (stage.StartsWith("candidate-", StringComparison.Ordinal))
                {
                    var review = Field<object>("sourceReview");
                    var restored = (System.Collections.IDictionary)review.GetType().GetProperty("Restored")!.GetValue(review)!;
                    await Wait(() => restored.Contains(entry.Id)
                        && !(bool)review.GetType().GetProperty("Updating")!.GetValue(review)!, "publish " + file.Label);
                    await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                }
                var diagram = Field<FlowDiagram>("diagram");
                var key = (string)windowType.GetProperty("AnnotationKey", Members)!.GetValue(window)!;
                var mermaid = Field<string>("mermaid");
                var independentlyComputedKey = Hex(Encoding.UTF8.GetBytes($"{file.Label}\n{entry.Signature}\n{entry.Source.Offset}\n{mermaid}"));
                Check(key == independentlyComputedKey, "diagram key " + file.Label);
                var source = File.ReadAllText(file.Path);
                var auditOffset = source.IndexOf("audit();", StringComparison.Ordinal);
                var audit = diagram.Nodes.Single(n => n.Kind == NodeKind.Call && n.Source?.Offset == auditOffset
                    && n.Source.Length == "audit()".Length);
                var returnOffset = source.IndexOf("return false;", StringComparison.Ordinal);
                var removed = diagram.Nodes.Where(n => n.Kind == NodeKind.Transfer && n.Source?.Offset == returnOffset
                    && n.Source.Length == "return false;".Length).ToArray();
                Check(removed.Length == (old && changed ? 1 : 0), "return role " + file.Label);
                var viewport = new PreviewViewport(17, 29, 1.25);
                if (save)
                {
                    if (removed.Length == 1) Annotate(removed[0].Id, "gray");
                    Call("SelectNode", hiddenSelection ? removed.Single() : audit, true);
                    if (scroll)
                    {
                        var visibleEditor = Field<TextEditor>("Editor");
                        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        visibleEditor.ScrollToVerticalOffset(312);
                        visibleEditor.UpdateLayout();
                        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        Check(visibleEditor.VerticalOffset > 100, "establish a nonzero source scroll");
                    }
                    Call("OnPreviewMessage", "viewport", JsonSerializer.SerializeToElement(viewport), Field<int>("version"));
                    // ChangeAnnotation is the same handler the SVG context menu invokes; it immediately saves.
                    Annotate(audit.Id, "mark");
                    File.Copy(statePath, original);
                    if (stage == "old-save")
                        LegacyProof.Capture(original, FileHash(original), commit, key, projectFile, project, file, entry,
                            Field<SourceFile?>("source"), Field<RazorSourceFile?>("razorSource"),
                            Field<JavaScriptSourceFile?>("javaScriptSource"), Field<CallExclusions>("excludedCalls"));
                }
                else File.Copy(Path.Combine(seeds, tag + ".json"), original);
                var saved = FileViewState.Read(original) ?? throw new InvalidDataException(original);
                var history = Field<Dictionary<string, NodeAnnotations>>("annotationHistory");
                var actual = history.GetValueOrDefault(key) ?? new NodeAnnotations();
                if (firstUse)
                {
                    Check((bool)Call("SaveFileState")!, "commit first-use decision");
                    observations.Add(ReceiptRebinding.FirstUse(statePath, original, key, audit.Id, actual, source,
                        Field<FlowNode?>("selectedNode")?.Id, Field<PreviewViewport?>("viewport")));
                    continue;
                }
                if (rollback)
                {
                    Check(actual.Marked.SetEquals([audit.Id]), "pre63 restores historical root beside v2");
                    observations.Add(ReceiptRebinding.Rollback(statePath, key, audit.Id, () => Annotate(audit.Id, "clear")));
                    continue;
                }
                if (bindingStage)
                {
                    Call("SaveFileState");
                    observations.Add(ReceiptRebinding.Check(stage, statePath, original, key, audit.Id, actual, source, seeds));
                    continue;
                }
                if (clearStage)
                {
                    observations.Add(await ClearRestart.CheckAsync(stage, window, entry.Id, key, audit.Id,
                        original, statePath, output, seeds));
                    continue;
                }
                var expectMark = save || !changed || stage is "old-reopen" or "candidate-exact" or "candidate-proof";
                if (collision && !old) expectMark = false;
                var expectViewport = expectMark && (stage != "candidate-proof" || !changed);
                var browser = native ? await NativeRestoration.VerifyAsync(window, audit, expectMark, changed, viewport, hiddenSelection) : null;
                var selected = Field<FlowNode?>("selectedNode")?.Id;
                var restoredViewport = Field<PreviewViewport?>("viewport");
                var editor = Field<TextEditor>("Editor");
                Check(actual.Marked.SetEquals(expectMark ? [audit.Id] : []), "explicit mark " + file.Label);
                Check(actual.GrayRoots.SetEquals(removed.Select(n => n.Id)), "gray root " + file.Label);
                var expectedSelected = hiddenSelection ? (old ? removed.Single().Id : null) : (expectMark ? audit.Id : null);
                Check(selected == expectedSelected, "selection " + file.Label);
                if (!native) Check(restoredViewport == (expectViewport ? viewport : null), "viewport " + file.Label);
                Check(editor.TextArea.Caret.Line == saved.SourceLine && editor.TextArea.Caret.Column == saved.SourceColumn,
                    "independent caret " + file.Label);
                if (scroll)
                {
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Check(saved.SourceScroll > 100 && Math.Abs(editor.VerticalOffset - saved.SourceScroll) < 1,
                        $"restored source scroll {editor.VerticalOffset} (expected {saved.SourceScroll})");
                }
                JsonElement? receipts = null;
                if (stage.StartsWith("candidate-", StringComparison.Ordinal))
                {
                    var opened = Field<object>("annotationFiles");
                    var state = opened.GetType().GetProperty("State")!.GetValue(opened)!;
                    var receiptMap = (System.Collections.IDictionary)state.GetType().GetProperty("Receipts")!.GetValue(state)!;
                    receipts = JsonSerializer.SerializeToElement(receiptMap.Values);
                }
                var explicitMarks = actual.Marked.ToArray();
                var explicitGray = actual.GrayRoots.ToArray();
                var manualReceipt = manual && changed ? await ManualConfirmation.Confirm(window, key, audit,
                    saved.Annotations[saved.Diagram!].Marked.Single(), FileHash(original), saved.Diagram!) : (JsonElement?)null;
                observations.Add(new { file = relative, projectPath = projectFile, sourcePath = file.Path, receipts, manualReceipt,
                    sourceSha256 = FileHash(file.Path), projectSha256 = FileHash(projectFile),
                    inputSha256 = Hex(Encoding.Unicode.GetBytes(source)),
                    originalSha256 = FileHash(original), savedKey = saved.Diagram, key, mermaid,
                    mermaidSha256 = Hex(Encoding.UTF8.GetBytes(mermaid)), entry, diagram, audit = new { audit.Id, audit.Source },
                    removed = removed.Select(n => new { n.Id, n.Source }), selected, viewport = restoredViewport,
                    mark = explicitMarks, gray = explicitGray, browser, sourceLine = saved.SourceLine, sourceColumn = saved.SourceColumn,
                    sourceScroll = editor.VerticalOffset });
                if (stage.StartsWith("candidate-", StringComparison.Ordinal) && FileHash(statePath) != FileHash(original))
                    throw new IOException("Candidate changed historical v1 bytes: " + file.Label);
                Console.WriteLine($"{stage} {file.Label}: {audit.Id} {key}, restored={expectMark}");
            }
            var report = new { stage, manualConfirmation = manual, hiddenSelection, collision, commit, os = Environment.OSVersion.VersionString, runtime = Environment.Version.ToString(),
                configuration = "Release", targetFramework = "net9.0", tracking = Array.Empty<string>(), products, observations };
            File.WriteAllText(Path.Combine(output, "observed.json"), JsonSerializer.Serialize(report, Json));
        }
        finally { window.Close(); }

        object? Call(string name, params object?[] args) => windowType.GetMethod(name, Members)!.Invoke(window, args);
        T Field<T>(string name) => (T)windowType.GetField(name, Members)!.GetValue(window)!;
        void Annotate(string id, string action) => Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id, action }));
    }

    internal static async Task Wait(Func<bool> condition, string operation)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException(operation);
            await Task.Delay(10);
        }
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidDataException(message);
    }

    private static string FileHash(string path) => Hex(File.ReadAllBytes(path));
    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
