using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

internal static class Program
{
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
        if (stage == "first-diagram-cost")
        {
            await FirstDiagram.RunAsync(input, output, commit);
            return;
        }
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
        if (stage.StartsWith("review-snapshot-", StringComparison.Ordinal))
        {
            await SavedReviewRestart.RunAsync(stage["review-snapshot-".Length..], input, output, seeds);
            return;
        }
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

        if (stage is "candidate-held-create" or "candidate-held-edit" or "candidate-held-reopen" or "candidate-held-repeat")
        {
            await HeldLifecycle.RunAsync(stage, input, output, seeds, commit);
            return;
        }
        throw new ArgumentException($"Unknown probe stage: {stage}");
    }

    internal static void CopyStateFiles(string earlier, string target)
    {
        foreach (var file in Directory.EnumerateFiles(earlier, "*.json", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(target, Path.GetRelativePath(earlier, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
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
}
