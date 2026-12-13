using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using Flow.Desktop;
using Flow.Analysis;
using Microsoft.Web.WebView2.Wpf;

internal static class FirstDiagram
{
    internal static async Task RunAsync(string input, string output, string commit)
    {
        var fixture = Path.Combine(output, "fixture");
        Directory.CreateDirectory(fixture);
        foreach (var name in new[] { "Synthetic.csproj", "NuGet.Config", "global.json" })
            File.Copy(Path.Combine(input, name), Path.Combine(fixture, name));
        foreach (var name in new[] { "A", "B" })
            File.WriteAllText(Path.Combine(fixture, name + ".cshtml"), """
                @page
                <script>
                function check(ok) { if (ok) accept(); else reject(); }
                function accept() {}
                function reject() {}
                </script>
                """ + string.Concat(Enumerable.Repeat("<p>Static row</p>\n", 5000)));
        var projectPath = Path.Combine(fixture, "Synthetic.csproj");
        using (var restore = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "restore", projectPath, "--verbosity", "quiet" },
            WorkingDirectory = fixture, CreateNoWindow = true, UseShellExecute = false
        })!)
        {
            await restore.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            if (restore.ExitCode != 0) throw new InvalidOperationException("Fixture restore failed.");
        }

        using var observed = Environment.GetEnvironmentVariable("FLOW_BENCH_DETAILS") == "1" ? new Details() : null;
        using var activity = observed is null ? null : new ActivityListener
        {
            ShouldListenTo = s => s.Name is "Flow.Razor" or "Flow.AnnotationEvidence",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a => observed.Samples.Enqueue(new(a.OperationName, a.Duration.TotalMilliseconds))
        };
        if (activity is not null) ActivitySource.AddActivityListener(activity);

        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainWindow);
        var product = type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        if (!product.EndsWith(commit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Wrong product version: " + product);

        var start = Stopwatch.GetTimestamp();
        var window = new MainWindow();
        try
        {
            window.Show();
            await Invoke("OpenProjectAsync", projectPath, null);
            var projectMs = Elapsed(start);
            var files = Field<ProjectSession>("project").Files;
            var first = await Open(files.Single(f => Path.GetFileName(f.Path) == "A.cshtml"));
            var switchTo = await Open(files.Single(f => Path.GetFileName(f.Path) == "B.cshtml"));
            var back = await Open(files.Single(f => Path.GetFileName(f.Path) == "A.cshtml"));
            var result = new { product, projectMs, first, switchTo, back,
                webView = Field<WebView2CompositionControl>("Web").CoreWebView2.Environment.BrowserVersionString };
            var json = JsonSerializer.Serialize(result);
            File.WriteAllText(Path.Combine(output, "timing.json"), json);
            Console.WriteLine(json);

            async Task<object> Open(ProjectFile file)
            {
                observed?.Samples.Clear();
                var at = Stopwatch.GetTimestamp();
                await Invoke("LoadFileAsync", file);
                var sourceAndGraphMs = Elapsed(at);
                await Program.Wait(() => Field<bool>("rendered"), "real WebView2 diagram");
                var renderMs = Elapsed(at);
                var nodes = await Field<WebView2CompositionControl>("Web").CoreWebView2
                    .ExecuteScriptAsync("document.querySelectorAll('#graph [data-flow-id]').length")
                    .WaitAsync(TimeSpan.FromSeconds(5));
                if (!int.TryParse(nodes, out var actual) || actual < 2 || Field<ProjectFile>("currentFile") != file)
                    throw new InvalidOperationException("Expected rendered nodes for " + file.Path);
                return new { sourceAndGraphMs, renderMs, nodes = actual, layout = Field<string>("renderedLayout"), details = observed?.Samples.ToArray() };
            }

            T Field<T>(string name) => (T)type.GetField(name, members)!.GetValue(window)!;
            Task Invoke(string name, params object?[] args) => (Task)type.GetMethod(name, members)!.Invoke(window, args)!;
        }
        finally { window.Close(); }
    }

    private sealed record Sample(string Phase, double Ms);

    private sealed class Details : EventListener
    {
        public ConcurrentQueue<Sample> Samples { get; } = new();
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "CSharpFlowViewer-Performance") EnableEvents(source, EventLevel.Informational, (EventKeywords)1);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventId is 1 or 3 && e.Payload is [string phase, double ms, ..]) Samples?.Enqueue(new(phase, ms));
        }
    }

    private static double Elapsed(long at) => Stopwatch.GetElapsedTime(at).TotalMilliseconds;
}
