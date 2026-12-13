using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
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

internal static partial class Program
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static Dictionary<string, NodeAnnotations> ReadSeed(string path)
    {
        using var fixture = JsonDocument.Parse(File.ReadAllBytes(path));
        return fixture.RootElement.GetProperty("Annotations").Deserialize<Dictionary<string, NodeAnnotations>>()
            ?? throw new InvalidDataException("Generate annotation files with density 'seed' first.");
    }

    private static readonly Type WindowType = typeof(MainWindow);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_CLI_TELEMETRY_OPTOUT", "1");
            Environment.SetEnvironmentVariable("MSBUILD_TELEMETRY_OPTOUT", "1");
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            if (args is ["generate" or "generate-restore", var directory])
            {
                Fixtures.Generate(Path.GetFullPath(directory), completeRazor: args[0] == "generate-restore");
                return 0;
            }
            var smoke = args is ["smoke"];
            var nativeSmoke = args is ["native-smoke"];
            var restoreCost = args is ["restore-cost", _, _, _, "save" or "reopen" or "reopen-held"];
            if (!smoke && !nativeSmoke && !restoreCost && (args.Length != 8 || args[0] != "measure"))
                throw new ArgumentException("smoke | native-smoke | generate|generate-restore <fixture-dir> | measure <fixture-dir> <case> <clicks> <warmup> <series> <sha> <density> | restore-cost <fixture-dir> <case> <state-dir> save|reopen|reopen-held");
            var data = restoreCost ? Path.GetFullPath(args[3]) : Path.Combine(Path.GetTempPath(), "flow-review-" + Guid.NewGuid().ToString("N"));
            IsolatedViewer.Redirect(data);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/{WindowType.Assembly.GetName().Name};component/Styles.xaml")
            });
            Environment.SetEnvironmentVariable("DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE", "true");
            Environment.SetEnvironmentVariable("MSBUILDDISABLENUGETSDKRESOLVER", "1");
            Environment.SetEnvironmentVariable("MSBuildEnableWorkloadResolver", "false");
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            if (smoke)
            {
                ReviewSmoke.Run();
                return 0;
            }
            var frame = new DispatcherFrame();
            var task = restoreCost ? MeasureRestoreCostAsync(Path.GetFullPath(args[1]), args[2], data, args[4])
                : nativeSmoke ? NativeReviewSmoke.RunAsync() : MeasureAsync(Path.GetFullPath(args[1]), args[2], int.Parse(args[3]),
                int.Parse(args[4]), int.Parse(args[5]), args[6], args[7]);
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke((Action)(() => frame.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
            if (task is Task<object> measurement) Console.WriteLine(JsonSerializer.Serialize(measurement.Result));
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static async Task<object> MeasureAsync(string root, string selected, int clicks, int warmup, int series, string sha, string density)
    {
        if (clicks <= 0 || warmup < 0 || series < 0) throw new ArgumentOutOfRangeException(nameof(clicks));
        var fixture = Fixtures.Read(root, selected == "javascript-razor" ? "javascript" : selected);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var token = timeout.Token;
        using var events = new Timings();
        var products = Directory.EnumerateFiles(AppContext.BaseDirectory, "Flow.*.dll")
            .Append(WindowType.Assembly.Location).OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .Select(path => new {
                name = Path.GetFileName(path),
                sha256 = Convert.ToHexString(ReadHash(path)),
                version = FileVersionInfo.GetVersionInfo(path).ProductVersion
            }).ToArray();
        if (sha.Length != 40 || products.Any(p => p.version?.EndsWith(sha, StringComparison.OrdinalIgnoreCase) != true))
            throw new InvalidDataException("Product assembly informational version does not identify the requested commit: "
                + string.Join(", ", products.Select(p => $"{p.name}={p.version}")));
        var probeSha256 = Convert.ToHexString(ReadHash(typeof(Program).Assembly.Location));
        var cpuStart = CpuTimes();
        var start = Stopwatch.GetTimestamp();
        using var project = await ProjectLoader.OpenAsync(Path.Combine(root, "Synthetic.csproj"), new("Release", "net9.0"), token);
        var projectMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var file = project.Files.Single(f => f.Path == Path.GetFullPath(fixture.Path, root));
        var window = new MainWindow();
        foreach (var startup in new[] { "StartPreview", "RestoreProject" })
            window.Loaded -= (RoutedEventHandler)WindowType.GetMethod(startup, Members)!.CreateDelegate(typeof(RoutedEventHandler), window);
        window.Width = 1200;
        window.Height = 760;
        Set("previewUnavailable", true);
        Set("dark", true);
        Set("excludedCalls", new CallExclusions(["Ignored"]));
        Invoke("ApplyTheme");
        var editor = Get<TextEditor>("Editor");
        var label = Get<TextBlock>("SourceReviewLabel");
        var next = Get<Button>("NextUnannotatedButton");
        var previous = Get<Button>("PreviousUnannotatedButton");
        var coldStart = Stopwatch.GetTimestamp();
        var allocatedStart = GC.GetTotalAllocatedBytes(precise: true);
        try
        {
            RazorSourceFile? razorContext = selected == "javascript-razor"
                ? await project.ReadRazorAsync(project.Files.Single(f => f.IsRazor), token) : null;
            var cs = !file.IsJavaScript && !file.IsRazor ? await project.ReadAsync(file,token) : null;
            var rz = file.IsRazor ? await project.ReadRazorAsync(file,token) : null;
            var js = file.IsJavaScript ? await project.ReadJavaScriptAsync(file,token,razorContext) : null;
            var parseMs = Stopwatch.GetElapsedTime(coldStart).TotalMilliseconds;
            var entries = cs?.Methods ?? rz?.Entries ?? js!.Entries;
            var loaded = Activator.CreateInstance(WindowType.GetNestedType("LoadedSource", BindingFlags.NonPublic)!,
                new object?[] { cs, rz, js, null });
            var inputPath = Path.Combine(root, "annotations", selected + "-" + density + ".json");
            var saved = density is "none" or "seed" ? null : ReadSeed(inputPath);
            var savedSha = saved is null ? null : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(inputPath)));
            var roots = saved?.Values.Sum(annotations => annotations.Marked.Count + annotations.GrayRoots.Count) ?? 0;
            if (saved is not null)
                foreach (var (key, annotation) in saved) Get<Dictionary<string, NodeAnnotations>>("annotationHistory")[key] = annotation;
            Invoke("ApplyLoadedFile", file, loaded, Path.Combine(root,"unused-state.json"), null);
            Set("fileStatePath", null);
            window.Measure(new Size(1200,760));
            window.Arrange(new Rect(0,0,1200,760));
            await Layout();
            if (window.IsLoaded || Get<bool>("ready") || Get<object?>("project") is not null || Application.Current.Windows.Count != 1)
                throw new InvalidOperationException("The isolated benchmark unexpectedly entered product startup.");
            if (!next.IsEnabled || !previous.IsEnabled || Get<bool>("busy"))
                throw new InvalidOperationException("The source toolbar is not ready at the measured milestone.");
            var interactiveMs = Stopwatch.GetElapsedTime(coldStart).TotalMilliseconds;
            var review = Get<object>("sourceReview");
            var groups = Get<IDictionary>("sourceAnnotationGroups");
            double? firstPaint = null;
            while (Property<bool>(review, "Updating"))
            {
                token.ThrowIfCancellationRequested();
                if (firstPaint is null && PaintCount() > 0)
                    firstPaint = Stopwatch.GetElapsedTime(coldStart).TotalMilliseconds;
                await Task.Delay(1, token);
            }
            await Layout();
            var coverageMs = Stopwatch.GetElapsedTime(coldStart).TotalMilliseconds;
            var counts = Property<IDictionary>(review,"Entries");
            var reviewedEntries = counts.Count;
            var candidateRows = counts.Values.Cast<object>().Select(entry =>
            {
                var sites = Property<object>(entry, "Sites");
                return (Key: Property<string?>(entry,"Key"), Nodes: Property<FlowNode[]>(sites,"Candidates"));
            }).ToArray();
            var candidates = candidateRows.Sum(row=>row.Nodes.Length);
            var colorizerType = Get<object>("editorAnnotations").GetType();
            string BrushColor(string field) =>
                ((System.Windows.Media.SolidColorBrush)colorizerType.GetField(field, BindingFlags.Static | BindingFlags.NonPublic)!
                    .GetValue(null)!).Color.ToString();
            var mark = BrushColor("DarkMark");
            var gray = BrushColor("DarkGrayBackground");
            var dimText = BrushColor("DarkGray");
            var painted = Ranges().Select(r => {
                var marked = Property<bool>(r, "Marked");
                return new {
                    offset = Property<int>(r, "StartOffset"), length = Property<int>(r, "Length"),
                    background = marked ? mark : gray, foreground = marked ? null : dimText
                };
            }).ToArray();
            var coverage = label.Text;
            if (density == "seed")
                Seed(candidateRows);
            var coldAllocated = GC.GetTotalAllocatedBytes(precise:true) - allocatedStart;
            var coldJump = await Jump(0, true, 0, -1);
            for (int i = 0; i < warmup; i++) await Replay(i,-1);
            var warmPhaseStart = events.Rows.Count;
            var warmAllocStart = GC.GetTotalAllocatedBytes(precise:true);
            var warm = new List<JumpResult>(clicks * series);
            for (int repeat = 0; repeat < series; repeat++)
                for (int i = 0; i < clicks; i++) warm.Add(await Replay(i,repeat));
            var warmAllocated = GC.GetTotalAllocatedBytes(precise:true) - warmAllocStart;
            using var process = Process.GetCurrentProcess();
            var cpuEnd = CpuTimes();
            double? systemCpuPercent = cpuStart.HasValue && cpuEnd.HasValue && cpuEnd.Value.Total > cpuStart.Value.Total
                ? 100.0 * (1.0 - (double)(cpuEnd.Value.Idle - cpuStart.Value.Idle) / (cpuEnd.Value.Total - cpuStart.Value.Total))
                : null;
            var memory = new { process.PeakWorkingSet64, ManagedHeapBytes=GC.GetTotalMemory(false),
                Gc=Enumerable.Range(0,3).Select(GC.CollectionCount).ToArray(), System.Runtime.GCSettings.IsServerGC,
                latencyMode=System.Runtime.GCSettings.LatencyMode.ToString(), processCpuMs=process.TotalProcessorTime.TotalMilliseconds };
            // An untimed linear search oracle over per-entry sites, not the shared index or navigation implementation.
            CheckTranscript(counts, entries, cs is not null, warm.Prepend(coldJump));

            return new
            {
                schema = 2, systemCpuPercent, detailed=Detailed, sha, products, probeSha256, clicks, warmup, series, warmPhaseStart,
                counters=events.Counters, selected, fixture.Lines, fixture.Sha256, seed=Fixtures.Seed, sourceLength = editor.Document.TextLength,
                density, savedSha, roots, savedGroups=groups.Count, paintRanges=painted.Length, painted, entries=entries.Count, reviewedEntries,
                graphCandidateOccurrences=candidates, projectMs, parseMs, interactiveMs, reviewCoverageAndPaintMs=coverageMs,
                firstPaintObservedMs=firstPaint, coverage, coldJump, coldAllocated, warmAllocated,
                memory, navigationOracle="linear-per-entry-sites",
                runtime=RuntimeInformation.FrameworkDescription, architecture=RuntimeInformation.ProcessArchitecture.ToString(),
                os=RuntimeInformation.OSDescription, logicalCpu=Environment.ProcessorCount, dimensions="1200x760 DIP, dark",
                webView2="not started; installed Edge version is not an embedded-runtime measurement",
                cutoffBehavior="real WPF/AvalonEdit, preview list fallback, no app startup/last-project restore", warm, phases=events.Rows.ToArray()
            };

            int PaintCount()
            {
                return Ranges().Count();
            }

            IEnumerable<object> Ranges()
            {
                var colorizer = Get<object>("editorAnnotations");
                var ranges = colorizer.GetType().GetField("ranges",Members)!.GetValue(colorizer);
                return ranges is IEnumerable items ? items.Cast<object>() : throw new InvalidDataException("Editor ranges are unavailable.");
            }

            Task<JumpResult> Replay(int index,int repeat)
            {
                var length = editor.Document.TextLength;
                var offset = (index % 4) switch
                {
                    0 => length * (index % 9 + 1) / 10,
                    1 => length,
                    2 => length * (index % 9 + 1) / 10,
                    _ => 0
                };
                return Jump(offset, index % 4 <= 1,index,repeat);
            }

            async Task<JumpResult> Jump(int original, bool forward,int index,int repeat)
            {
                editor.Select(original,0);
                editor.CaretOffset = original;
                var aggregateVisits = events.Counters.GetValueOrDefault("review-entry-visit");
                var queryVisits = events.Counters.GetValueOrDefault("csharp-navigation-entry-visit");
                var before = Stopwatch.GetTimestamp();
                (forward ? next : previous).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                while (Get<bool>("busy"))
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Delay(1,token);
                }
                var afterOperation = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                var idleStart = Stopwatch.GetTimestamp();
                await Layout();
                var idleMs = Stopwatch.GetElapsedTime(idleStart).TotalMilliseconds;
                var node = Get<FlowNode?>("selectedNode");
                var matched = editor.SelectionLength > 0 && node?.Source is { } range &&
                    editor.SelectionStart == range.Offset && editor.SelectionLength == range.Length;
                if (!matched && editor.SelectionLength > 0)
                    throw new InvalidOperationException("Navigation selected a range distinct from the selected flow node.");
                if (matched && (original == editor.Document.TextLength && forward || original == 0 && !forward))
                    throw new InvalidOperationException("Boundary navigation wrapped unexpectedly.");
                return new(repeat,index,original,forward,matched,matched ? editor.SelectionStart : null,
                    matched ? editor.SelectionLength : null,matched ? node!.Kind.ToString() : null,
                    matched ? node!.Label : null, matched ? Get<MethodEntry?>("method")?.Id : null, matched ? node!.Id : null, afterOperation, idleMs,
                    events.Counters.GetValueOrDefault("review-entry-visit") - aggregateVisits,
                    events.Counters.GetValueOrDefault("csharp-navigation-entry-visit") - queryVisits);
            }

            void Seed((string? Key,FlowNode[] Nodes)[] rows)
            {
                var keyed = rows.Where(row=>row.Key is not null).GroupBy(row=>row.Key!,StringComparer.Ordinal)
                    .Select(group=>(Key:group.Key, Nodes:group.SelectMany(row=>row.Nodes).DistinctBy(n=>n.Id).OrderBy(n=>n.Id,StringComparer.Ordinal)));
                foreach (var (mode, percent) in new[] { ("sparse",10), ("dense",50), ("all",100), ("stale",10) })
                {
                    var state = new Dictionary<string,NodeAnnotations>(StringComparer.Ordinal);
                    foreach (var row in keyed)
                    foreach (var node in row.Nodes)
                    {
                        var value=SHA256.HashData(Encoding.UTF8.GetBytes($"{Fixtures.Seed}|{row.Key}|{node.Id}"))[0];
                        if (value * 100 >= percent * 256) continue;
                        if (!state.TryGetValue(row.Key,out var item)) state.Add(row.Key,item=new());
                        // Explicit marks avoid choosing a new product-dependent gray-dominance rule.
                        item.Marked.Add(node.Id);
                    }
                    if (mode == "stale") state.Add(new string('0',64),new NodeAnnotations { Marked=["n1"] });
                    var seedPath=Path.Combine(root,"annotations",selected+"-"+mode+".json");
                    if (File.Exists(seedPath)) throw new IOException("Refusing to overwrite benchmark annotation seeds.");
                    Directory.CreateDirectory(Path.GetDirectoryName(seedPath)!);
                    using var seedFile = new FileStream(seedPath, FileMode.CreateNew);
                    JsonSerializer.Serialize(seedFile, new { Annotations = state });
                }
            }
        }
        finally
        {
            Set("fileStatePath",null);
            window.Close();
        }

        async Task Layout() =>
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ApplicationIdle, token);
        T Get<T>(string name) => (T)(WindowType.GetField(name,Members) ??
            throw new MissingFieldException(WindowType.Name,name)).GetValue(window)!;
        void Set(string name, object? value) => WindowType.GetField(name,Members)!.SetValue(window,value);
        object? Invoke(string name, params object?[] args) => WindowType.GetMethod(name,Members)!.Invoke(window,args);
    }

    // Windows FILETIME is a 64-bit count of 100 ns ticks; kernel time includes idle.
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    private static (long Idle, long Total)? CpuTimes() =>
        GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : null;

    private static byte[] ReadHash(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    private readonly record struct Spot(int Offset, int Length, NodeKind Kind, string Label)
    {
        public int Compare(Spot other)
        {
            var order = (Offset, Length, Kind).CompareTo((other.Offset, other.Length, other.Kind));
            return order != 0 ? order : StringComparer.Ordinal.Compare(Label, other.Label);
        }
    }

    private static void CheckTranscript(IDictionary analyzed, IReadOnlyList<MethodEntry> methods, bool csharp,
        IEnumerable<JumpResult> jumps)
    {
        var reviewed = new HashSet<Spot>();
        var entries = methods.ToDictionary(m => m.Id);
        var choices = new List<(Spot Spot, MethodEntry Entry, string Node)>();
        foreach (DictionaryEntry item in analyzed)
        {
            var entry = entries[(int)item.Key];
            var sites = Property<object>(item.Value!, "Sites");
            if (!csharp)
                foreach (var p in Property<IDictionary>(sites, "Reviewed").Keys)
                    reviewed.Add(new(Property<int>(p,"Offset"), Property<int>(p,"Length"), Property<NodeKind>(p,"Kind"), Property<string>(p,"Label")));
            foreach (var node in Property<FlowNode[]>(sites, "Candidates"))
                choices.Add((new(node.Source!.Offset, node.Source.Length, node.Kind, node.Label), entry, node.Id));
        }
        foreach (var jump in jumps)
        {
            (Spot Spot, MethodEntry Entry, string Node)? best = null;
            foreach (var candidate in choices)
            {
                var spot = candidate.Spot;
                var bounds = candidate.Entry.Source;
                if (reviewed.Contains(spot) || (jump.Forward ? spot.Offset < jump.Origin : spot.Offset > jump.Origin)) continue;
                if (csharp && (jump.Forward ? bounds.Offset + bounds.Length < jump.Origin : bounds.Offset > jump.Origin)) continue;
                if (best is { } old)
                {
                    var order = spot.Compare(old.Spot);
                    if ((jump.Forward ? order > 0 : order < 0) || order == 0 && Rank(candidate.Entry).CompareTo(Rank(old.Entry)) >= 0) continue;
                }
                best = candidate;
            }
            if (best is not { } target ? jump.Found : !jump.Found || jump.EntryId != target.Entry.Id || jump.NodeId != target.Node
                || jump.Offset != target.Spot.Offset || jump.Length != target.Spot.Length || jump.Kind != target.Spot.Kind.ToString() || jump.Label != target.Spot.Label)
                throw new InvalidDataException($"Navigation disagrees with linear site oracle at offset {jump.Origin}, forward={jump.Forward}: expected {best}, observed {jump}.");
        }
        static (int, int, int) Rank(MethodEntry e) => (e.Source.Length, e.Source.Offset, e.Id);
    }

    private static T Property<T>(object instance,string name) => (T)(instance.GetType().GetProperty(name,Members) ??
        throw new MissingMemberException(instance.GetType().Name,name)).GetValue(instance)!;

    private sealed record JumpResult(int Series,int Index,int Origin,bool Forward,bool Found,int? Offset,int? Length,string? Kind,string? Label,int? EntryId,string? NodeId,
        double OperationMs,double UntilIdleMs, long AggregateEntryVisits, long CSharpNavigationEntryVisits);

    private sealed record PhaseRow(string Phase, double Milliseconds, int Version);

    private static bool Detailed => Environment.GetEnvironmentVariable("CFV_REVIEW_DETAIL") == "1";

    private sealed class Timings : EventListener
    {
        public ConcurrentDictionary<string,long> Counters { get; } = new();
        public ConcurrentQueue<PhaseRow> Rows { get; } = new();

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "CSharpFlowViewer-Performance") EnableEvents(eventSource, EventLevel.Informational, Detailed ? EventKeywords.All : (EventKeywords)2);
        }

        protected override void OnEventWritten(EventWrittenEventArgs data)
        {
            if (data.EventId == 1 && data.Payload is [string phase,double milliseconds,int version])
                Rows.Enqueue(new(phase,milliseconds,version));
            else if (data.EventId == 3 && data.Payload is [string stage, double elapsed])
                Rows.Enqueue(new(stage, elapsed, 0));
            else if (data.EventId == 2 && data.Payload is [string name, int value])
                Counters.AddOrUpdate(name, value, (_, old) => old + value);
        }
    }
}
