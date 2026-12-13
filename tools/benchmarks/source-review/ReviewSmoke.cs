using System.Collections;
using System.Diagnostics;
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

internal static class ReviewSmoke
{
    private const BindingFlags Member = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public static void Run()
    {
        const string fixture = """
            <script>
            function Alpha() { traceA(); traceB(); }
            function Beta() { traceC(); traceD(); }
            $(function() {
                Alpha();
                Beta();
            });
            </script>
            """;
        var statePath = Path.Combine(Path.GetTempPath(), "flow-review-smoke-" + Guid.NewGuid().ToString("N") + ".json");
        var file = new ProjectFile(null, "Fixture.cshtml", Path.GetFullPath(statePath + ".cshtml"));
        var original = new RazorSourceFile(fixture, file.Path);
        var window = new MainWindow();
        var type = typeof(MainWindow);
        foreach (var startup in new[] { "StartPreview", "RestoreProject" })
            window.Loaded -= (RoutedEventHandler)type.GetMethod(startup, Member)!.CreateDelegate(typeof(RoutedEventHandler), window);
        object? Read(object owner, string name) => owner.GetType().GetProperty(name, Member)!.GetValue(owner);
        T Field<T>(string name) => (T)type.GetField(name, Member)!.GetValue(window)!;
        void Set(string name, object? value) => type.GetField(name, Member)!.SetValue(window, value);
        object? Call(string name, params object?[] args) => type.GetMethod(name, Member)!.Invoke(window, args);
        object Review() => Field<object>("sourceReview");
        object Work() => Read(Review(), "Snapshot")!;
        var editor = Field<TextEditor>("Editor");
        var methods = Field<ListBox>("MethodsBox");
        var list = Field<ListBox>("NodesBox");
        var label = Field<TextBlock>("SourceReviewLabel");
        var diagramLabel = Field<TextBlock>("DiagramReviewLabel");
        var status = Field<TextBlock>("StatusText");
        var next = Field<Button>("NextUnannotatedButton");
        var previous = Field<Button>("PreviousUnannotatedButton");
        var cancel = Field<Button>("CancelOperationButton");
        Task PendingTask(object work) => (Task)Read(work, "Task")!;
        string Key() => (string)Read(window, "AnnotationKey")!;
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void AtStart() => editor.Select(0, 0);
        void Idle() => Wait(() => !Field<bool>("busy"), "navigator finished");
        void Reviewed() => Wait(() => Work() is { } cached && PendingTask(cached).IsCompletedSuccessfully
            && label.Text.Contains('/'), "complete file review");
        object Load(ProjectFile current, RazorSourceFile parsed) => Activator.CreateInstance(
            type.GetNestedType("LoadedSource", Member)!, [null, parsed, null, null])!;
        void Open(ProjectFile current, RazorSourceFile parsed, Dictionary<string, NodeAnnotations>? state = null)
        {
            if (state is not null)
                foreach (var (key, annotation) in state) Field<Dictionary<string, NodeAnnotations>>("annotationHistory")[key] = annotation;
            Call("ApplyLoadedFile", current, Load(current, parsed), statePath, null);
            Set("previewUnavailable", true);
            Set("fileStatePath", null);
        }
        void Switch(string name)
        {
            methods.SelectedItem = original.Entries.First(entry => entry.Name == name);
            Idle();
            Check(Field<MethodEntry>("method").Name == name, $"selected {name}");
        }
        void Annotate(FlowNode node, string action) => Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id=node.Id, action }));
        string Paint()
        {
            var colorizer = Field<object>("editorAnnotations");
            var ranges = (IEnumerable)colorizer.GetType().GetField("ranges", Member)!.GetValue(colorizer)!;
            return string.Join('|', ranges.Cast<object>().Select(item =>
                $"{Read(item, "StartOffset")}:{Read(item, "Length")}:{Read(item, "Marked")}"));
        }
        (object Work, Action Complete) HoldCompletedSnapshot()
        {
            var review = Review();
            var old = Work();
            var oldTask = PendingTask(old);
            var result = oldTask.GetType().GetProperty("Result")!.GetValue(oldTask)!;
            var source = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(result.GetType()),
                [TaskCreationOptions.RunContinuationsAsynchronously])!;
            var pending = (Task)Read(source, "Task")!;
            var replacement = Activator.CreateInstance(old.GetType(), [Read(old, "Revision"), pending])!;
            review.GetType().GetProperty("Snapshot")!.SetValue(review, replacement);
            return (replacement, () => source.GetType().GetMethod("SetResult")!.Invoke(source, [result]));
        }
        Action FailNextEntryRead(int? selected = null)
        {
            var review = Review();
            var entries = (IDictionary)Read(review, "Entries")!;
            var pending = (IDictionary)Read(review, "Pending")!;
            var id = selected ?? entries.Keys.Cast<int>().First();
            var entryType = entries[id]!.GetType();
            entries.Remove(id);
            var factory = typeof(Task).GetMethods().Single(method => method.Name == nameof(Task.FromException) && method.IsGenericMethod);
            pending.Add(id, factory.MakeGenericMethod(entryType).Invoke(null,
                [new InvalidOperationException("Intentional failed-analysis control")]));
            review.GetType().GetProperty("Snapshot")!.SetValue(review, null);
            return () => pending.Remove(id); // The synthetic producer owns this slot.
        }

        (Task Gate, Action Release) HoldEntry(int id)
        {
            var review = Review();
            var entries = (IDictionary)Read(review, "Entries")!;
            var pending = (IDictionary)Read(review, "Pending")!;
            var result = entries[id]!;
            var source = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(result.GetType()),
                [TaskCreationOptions.RunContinuationsAsynchronously])!;
            var gate = (Task)Read(source, "Task")!;
            entries.Remove(id);
            pending.Add(id, gate);
            review.GetType().GetProperty("Snapshot")!.SetValue(review, null);
            return (gate, () =>
            {
                pending.Remove(id);
                source.GetType().GetMethod("SetResult")!.Invoke(source, [result]);
            });
        }

        try
        {
            Open(file, original);
            Reviewed();
            Check(diagramLabel.Visibility == Visibility.Collapsed, "no function count before selecting an entry");
            var warm = Work();
            Switch("Alpha");
            var a = Field<FlowDiagram>("diagram").Nodes.First(node => node.Kind == NodeKind.Call && node.Label.Contains("traceA"));
            Check(diagramLabel.Visibility == Visibility.Visible && diagramLabel.Text == "確認済み 0/2", "list fallback counts only Alpha's two calls");
            var lastAlpha = Field<FlowDiagram>("diagram").Nodes.Single(node => node.Label.Contains("traceB"));
            // Let the review producer finish first, with the file aggregate still waiting on Beta.
            var (betaGate, releaseBeta) = HoldEntry(original.Entries.Single(entry => entry.Name == "Beta").Id);
            var graph = Field<FlowDiagram>("diagram");
            var roots = new NodeAnnotations { Marked = [lastAlpha.Id] };
            var markWork = new TaskCompletionSource<HashSet<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            Set("markCalculation", (graph, roots.Marked, markWork.Task));
            Annotate(lastAlpha, "mark");
            Wait(() => diagramLabel.Text == "確認済み 2/2", "Alpha review producer published the edit");
            markWork.SetResult(roots.VisibleMarks(graph));
            Pump();
            Check(!betaGate.IsCompleted && !PendingTask(Work()).IsCompleted && Paint().Length > 0,
                "active source mark is painted before file coverage completes");
            releaseBeta();
            Reviewed();
            Check(diagramLabel.Text == "確認済み 2/2", "explicit and automatic marks count once");
            Switch("Beta");
            Check(diagramLabel.Text == "確認済み 0/2" && !label.Text.StartsWith("確認済み 0/"), "Beta is unreviewed independently of file coverage");
            var alphaId = original.Entries.Single(entry => entry.Name == "Alpha").Id;
            var betaId = Field<MethodEntry>("method").Id;
            var (alphaRead, releaseAlpha) = HoldEntry(alphaId);
            Switch("Alpha");
            Check(!alphaRead.IsCompleted && diagramLabel.Text == "確認済み 集計中…", "Alpha's count waits without showing the old result");
            ((IDictionary)Read(Review(), "Entries")!).Remove(betaId);
            Call("UpdateReviewCoverage", Review());
            Switch("Beta");
            Wait(() => diagramLabel.Text == "確認済み 0/2", "Beta can finish while Alpha is held");
            Check(!alphaRead.IsCompleted && !PendingTask(Work()).IsCompleted, "cold Beta count is independent of a blocked file aggregate");
            releaseAlpha();
            Reviewed();
            Pump();
            Check(diagramLabel.Text == "確認済み 0/2", "late Alpha count cannot overwrite Beta");
            Switch("Alpha");
            Wait(() => diagramLabel.Text == "確認済み 2/2", "Alpha's previous annotations are visible on return");
            Annotate(lastAlpha, "clear");
            Reviewed();
            Check(diagramLabel.Text == "確認済み 0/2", "clearing the mark removes the automatic upstream mark");
            var importPath = statePath + ".import";
            try
            {
                File.WriteAllText(importPath, JsonSerializer.Serialize(new { Version = 1, Diagram = Key(), Annotations = new NodeAnnotations { GrayRoots = [a.Id] } }));
                Call("ImportAnnotationsFromFile", Key(), importPath);
                Reviewed();
                Check(diagramLabel.Text == "確認済み 2/2", "imported gray root and downstream gray update the function count");
                Annotate(a, "clear");
                Reviewed();
            }
            finally { File.Delete(importPath); }
            warm = Work();
            var history = Field<object>("history");
            var itemType = history.GetType().GetGenericArguments()[0];
            var item = Activator.CreateInstance(itemType,
                [file, Field<MethodEntry>("method").Id, a.Id, original, null, Enum.ToObject(itemType.GetGenericArguments()[5], 0)]);
            history.GetType().GetMethod("Push")!.Invoke(history, [item]);
            AtStart();
            Click(next);
            Idle();
            var selected = Field<FlowNode>("selectedNode");
            Check(selected.Source!.Offset == editor.SelectionStart && selected.Source.Length == editor.SelectionLength
                && Equals(list.SelectedItem, selected), "real toolbar button selects exact AvalonEdit span and list row");
            Check(ReferenceEquals(warm, Work()), "warm next reuses the complete revision snapshot");
            Check((int)Read(history, "Count")! == 1, "jump does not alter F12 return history");
            var atEnd = editor.Document.TextLength;
            editor.Select(atEnd, 0);
            Click(next);
            Idle();
            Check(editor.SelectionStart == atEnd && status.Text.Contains("ありません"), "end of file has no wrap");
            Click(previous);
            Idle();
            Check(editor.SelectionStart < atEnd && ReferenceEquals(warm, Work()), "warm previous shares the same snapshot");

            Switch("Alpha");
            var (held, release) = HoldCompletedSnapshot();
            AtStart();
            Click(next);
            Check(Field<bool>("busy") && !PendingTask(held).IsCompleted, "cold jump waits for shared revision");
            var cancelAt = Stopwatch.GetTimestamp();
            Click(cancel);
            Idle();
            Console.WriteLine($"Cancellation (button to WPF idle, held aggregate): {Stopwatch.GetElapsedTime(cancelAt).TotalMilliseconds:F3} ms");
            Check(editor.SelectionStart == 0 && editor.SelectionLength == 0 && status.Text.Contains("中断"),
                "cancel releases the WPF operation, preserving editor");
            Check(!PendingTask(held).IsCompleted && ReferenceEquals(held, Work()), "canceling one waiter does not cancel shared coverage work");
            release();
            Pump();
            Click(next);
            Idle();
            Check(editor.SelectionLength > 0 && ReferenceEquals(held, Work()), "retry after cancellation uses the completed work");

            Switch("Alpha");
            var (stale, finishStale) = HoldCompletedSnapshot();
            AtStart();
            Click(next);
            Annotate(a, "mark");
            var alphaKey = Key();
            Reviewed();
            Check(!ReferenceEquals(stale, Work()) && Paint().Length > 0, "annotation invalidates in-flight snapshot and updates source paint");
            finishStale();
            Idle();
            Check(editor.SelectionLength == 0 && status.Text.Contains("変わりました"),
                "late pre-mark snapshot cannot move the caret");
            Click(next);
            Idle();
            Check(editor.SelectionStart != a.Source!.Offset, "fresh jump skips the reviewed source spot");

            Switch("Alpha");
            var (caretStale, finishCaret) = HoldCompletedSnapshot();
            AtStart();
            Click(next);
            editor.Select(1, 0);
            finishCaret();
            Idle();
            Check(PendingTask(caretStale).IsCompleted && editor.SelectionStart == 1 && editor.SelectionLength == 0,
                "changing caret while waiting cancels applying the old search");

            var expectedLabel = label.Text;
            var releaseFailure = FailNextEntryRead();
            AtStart();
            Click(next);
            Idle();
            releaseFailure();
            Check(editor.SelectionLength == 0 && status.Text.Contains("完了できません"), "hard analysis failure may not use an incomplete index to jump");
            releaseFailure = FailNextEntryRead();
            Call("UpdateReviewCoverage", Review());
            Wait(() => !(bool)Read(Review(), "Updating")!, "failed entry reports partial coverage");
            releaseFailure();
            Check(Work() is null && !label.Text.Contains('%') && label.ToolTip.ToString()!.Contains("部分解析"),
                "failed analysis is reported as incomplete and never cached as completed coverage");
            Click(next);
            Idle();
            Check(editor.SelectionLength > 0, "hard analysis failure invalidates the result and supports retry");

            // At EOF the navigation consumer cannot change diagrams or repaint as a side effect of selection.
            Switch("Alpha");
            var expectedPaint = Paint();
            Check(expectedPaint.Length > 0, "valid marked range captured before restore");
            var alpha = original.Entries.Single(entry => entry.Name == "Alpha");
            var beta = original.Entries.Single(entry => entry.Name == "Beta");
            var groups = Field<IDictionary>("sourceAnnotationGroups");
            groups.Remove(alphaKey);
            Call("RefreshSourceAnnotations");
            var keys = (HashSet<string>)Read(Review(), "SavedPaintKeys")!;
            keys.Add(alphaKey);
            keys.Add("absent from all current diagrams");
            releaseFailure = FailNextEntryRead(alpha.Id);
            Call("UpdateReviewCoverage", Review());
            Wait(() => !(bool)Read(Review(), "Updating")!, "failed restore completed");
            releaseFailure();
            Check(Work() is null && Paint() == "" && !label.Text.Contains('%'), "failure leaves incomplete coverage and no invented saved range");
            editor.Select(editor.Document.TextLength, 0);
            Click(next);
            Idle();
            var outcomes = new List<(bool Passed, string Invariant)> {
                (label.Text == expectedLabel, "navigation recovery publishes complete coverage"),
                (Paint() == expectedPaint, "navigation recovery publishes exact paint despite unmatched saved key")
            };

            // The real aggregate is blocked inside its entry loop, not replaced by a completed fake result.
            var (gate, releaseEntry) = HoldEntry(beta.Id);
            Call("UpdateReviewCoverage", Review());
            var first = PendingTask(Work());
            Check(!first.IsCompleted && !gate.IsCompleted, "aggregate is suspended on shared entry work");
            using var waiting = new CancellationTokenSource();
            var waiter = (Task)Call("ReadReviewSnapshotAsync", Review(), Field<long>("annotationRevision"), waiting.Token)!;
            waiting.Cancel();
            Wait(() => waiter.IsCompleted, "waiter cancellation");
            outcomes.Add((waiter.IsCanceled && !first.IsCompleted && !gate.IsCompleted, "waiter cancellation leaves aggregate and entry alive"));
            Annotate(a, "mark");
            var timer = Stopwatch.StartNew();
            while (!first.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(3)) Pump();
            outcomes.Add((first.IsCompleted && !gate.IsCompleted, "obsolete revision stops before shared entry is released"));
            releaseEntry();
            Reviewed();
            Check(!ReferenceEquals(first, PendingTask(Work())), "new revision completed independently of obsolete aggregate");
            Annotate(a, "mark");
            Reviewed();
            foreach (var (passed, invariant) in outcomes)
                Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {invariant}");
            Check(outcomes.All(item => item.Passed), "recovery and lifetime invariants");

            var saved = new Dictionary<string, NodeAnnotations>(Field<Dictionary<string, NodeAnnotations>>("annotationHistory"));
            File.WriteAllText(statePath, JsonSerializer.Serialize(saved));
            var other = new ProjectFile(null, "Other.cshtml", file.Path + ".other.cshtml");
            var (oldFileGate, finishOldFile) = HoldEntry(alpha.Id);
            Call("UpdateReviewCoverage", Review());
            var oldFileBuild = PendingTask(Work());
            Check(!oldFileBuild.IsCompleted, "file switch begins with real aggregate suspended at an entry");
            AtStart();
            Click(next);
            Call("ResetFile", false);
            Open(other, new RazorSourceFile(fixture, other.Path));
            Reviewed();
            Check(diagramLabel.Visibility == Visibility.Collapsed, "old badge is hidden on file switch");
            Check(oldFileBuild.IsCompleted && !oldFileGate.IsCompleted, "reset releases old aggregate without waiting for a late entry");
            finishOldFile();
            Idle();
            Check(Paint() == "" && label.Text.Contains("0/") && editor.SelectionLength == 0,
                "late result and coincident offsets stay isolated across file changes");
            Call("ResetFile", false);
            Open(file, original, JsonSerializer.Deserialize<Dictionary<string, NodeAnnotations>>(File.ReadAllText(statePath)));
            Reviewed();
            Check(Paint().Length > 0 && Field<Dictionary<string, NodeAnnotations>>("annotationHistory").Count == 1,
                "loaded fixture restores annotations before opening a diagram");
            Switch("Alpha");
            Check(diagramLabel.Text == "確認済み 1/2", "reopened function count includes the persisted mark");
            Check(alphaKey.Length == 64 && alphaKey == Key() && saved.ContainsKey(alphaKey),
                "fixture annotation key is byte-for-byte the same after reopening");

            var settingsStale = Review();
            Call("ResetSourceAnnotations");
            Field<object>("flowCache").GetType().GetMethod("Clear")!.Invoke(Field<object>("flowCache"), null);
            Call("StartSourceReview", file, Load(file, original));
            Reviewed();
            Check(!ReferenceEquals(settingsStale, Review()) && Paint().Length > 0,
                "review-generation reset (tracking-settings path) rebuilds without using old generation");

            Call("ResetFile", false);
            var csFile = new ProjectFile(null, "Fixture.cs", file.Path + ".cs");
            var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                "class Fixture { void Alpha() { Beta(); } void Beta() { Alpha(); } void Empty() {} }", path: csFile.Path);
            var cs = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Fixture", [tree],
                [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
            var parsed = new SourceFile(cs.GetSemanticModel(tree));
            var loaded = Activator.CreateInstance(type.GetNestedType("LoadedSource", Member)!, [parsed, null, null, null])!;
            Call("ApplyLoadedFile", csFile, loaded, statePath, null);
            Set("fileStatePath", null);
            Reviewed();
            var csLabel = label.Text;
            var firstMethod = parsed.Methods.OrderBy(entry => entry.Source.Offset).First();
            releaseFailure = FailNextEntryRead(firstMethod.Id);
            Call("UpdateReviewCoverage", Review());
            Wait(() => !(bool)Read(Review(), "Updating")!, "C# partial result");
            releaseFailure();
            Check(!label.Text.Contains('%') && Work() is null, "C# failure is not a complete index");
            AtStart();
            Click(next);
            Idle();
            Reviewed();
            Check(label.Text == csLabel && editor.SelectionLength > 0, "pruned C# search also restores complete file coverage on entry recovery");
            methods.SelectedItem = parsed.Methods.Single(entry => entry.Name == "Empty");
            Idle();
            Check(diagramLabel.Text == "確認済み 0/0", "function with only Start/End has no eligible source positions");
            releaseFailure = FailNextEntryRead(firstMethod.Id);
            methods.SelectedItem = firstMethod;
            Idle();
            Check(diagramLabel.Text == "確認済み 未確定", "failed function read is not shown as zero");
            // Only the selected-entry read failed; the file-wide revision was never published as incomplete.
            releaseFailure();
            Call("UpdateReviewCoverage", Review());
            Reviewed();
            Check(diagramLabel.Text == "確認済み 0/1", "successful retry restores the active function count");
        }
        finally
        {
            window.Close();
            File.Delete(statePath);
        }
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void Wait(Func<bool> ready, string description)
    {
        var watch = Stopwatch.StartNew();
        while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            Pump();
            Thread.Yield();
        }
        if (!ready()) throw new InvalidOperationException(description);
        Pump();
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }
}
