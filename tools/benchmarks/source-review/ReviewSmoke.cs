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
        void Open(ProjectFile current, RazorSourceFile parsed, FileViewState? state = null)
        {
            Call("ApplyLoadedFile", current, Load(current, parsed), statePath, state);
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
        void FailNextEntryRead()
        {
            var review = Review();
            var entries = (IDictionary)Read(review, "Entries")!;
            var pending = (IDictionary)Read(review, "Pending")!;
            var id = entries.Keys.Cast<int>().First();
            var entryType = entries[id]!.GetType();
            entries.Remove(id);
            var factory = typeof(Task).GetMethods().Single(method => method.Name == nameof(Task.FromException) && method.IsGenericMethod);
            pending.Add(id, factory.MakeGenericMethod(entryType).Invoke(null,
                [new InvalidOperationException("Intentional failed-analysis control")]));
            review.GetType().GetProperty("Snapshot")!.SetValue(review, null);
        }

        try
        {
            Open(file, original);
            Reviewed();
            var warm = Work();
            Switch("Alpha");
            var a = Field<FlowDiagram>("diagram").Nodes.First(node => node.Kind == NodeKind.Call && node.Label.Contains("traceA"));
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
            Click(cancel);
            Idle();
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

            FailNextEntryRead();
            AtStart();
            Click(next);
            Idle();
            Check(editor.SelectionLength == 0 && status.Text.Contains("完了できません"), "hard analysis failure may not use an incomplete index to jump");
            FailNextEntryRead();
            Call("UpdateReviewCoverage", Review());
            Wait(() => !(bool)Read(Review(), "Updating")!, "failed entry reports partial coverage");
            Check(Work() is null && !label.Text.Contains('%') && label.ToolTip.ToString()!.Contains("部分解析"),
                "failed analysis is reported as incomplete and never cached as completed coverage");
            Click(next);
            Idle();
            Check(editor.SelectionLength > 0, "hard analysis failure invalidates the result and supports retry");

            var saved = (FileViewState)Call("CaptureFileState")!;
            saved.Write(statePath);
            var other = new ProjectFile(null, "Other.cshtml", file.Path + ".other.cshtml");
            var (_, finishOldFile) = HoldCompletedSnapshot();
            AtStart();
            Click(next);
            Call("ResetFile", false);
            Open(other, new RazorSourceFile(fixture, other.Path));
            Reviewed();
            finishOldFile();
            Idle();
            Check(Paint() == "" && label.Text.Contains("0/") && editor.SelectionLength == 0,
                "late result and coincident offsets stay isolated across file changes");
            Call("ResetFile", false);
            Open(file, original, FileViewState.Read(statePath));
            Reviewed();
            Check(Paint().Length > 0 && Field<Dictionary<string, NodeAnnotations>>("annotationHistory").Count == 1,
                "persisted snapshot restores annotations before opening a diagram");
            Switch("Alpha");
            Check(alphaKey.Length == 64 && alphaKey == Key() && saved.Annotations.ContainsKey(alphaKey),
                "persisted annotation key is byte-for-byte the same after reopening");

            var settingsStale = Review();
            Call("ResetSourceAnnotations");
            Field<object>("flowCache").GetType().GetMethod("Clear")!.Invoke(Field<object>("flowCache"), null);
            Call("StartSourceReview", file, Load(file, original));
            Reviewed();
            Check(!ReferenceEquals(settingsStale, Review()) && Paint().Length > 0,
                "review-generation reset (tracking-settings path) rebuilds without using old generation");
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
