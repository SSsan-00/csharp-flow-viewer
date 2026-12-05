using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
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
    // Separate processes measure initial save and recovery. Both use the desktop's real project,
    // file picker, method selection, annotation and navigation handlers.
    private static async Task MeasureRestoreCostAsync(string root, string kind, string data, string operation)
    {
        var fixture = Fixtures.Read(root, kind);
        var file = Path.GetFullPath(fixture.Path, root);
        var methodName = kind switch
        {
            "csharp" or "small" => "Review000",
            "razor" => "view000",
            "javascript" => "review000",
            _ => throw new ArgumentException("Choose csharp, razor, javascript or small.")
        };
        var receiptPath = Path.Combine(data, "observed-root.json");
        var saving = operation == "save";
        if (saving == File.Exists(receiptPath)) throw new InvalidOperationException("Expected a fresh save or a previously recorded root for reopen.");
        var window = new MainWindow();
        T Field<T>(string name) => (T)WindowType.GetField(name, Members)!.GetValue(window)!;
        object? Call(string name, params object?[] args) => WindowType.GetMethod(name, Members)!.Invoke(window, args);
        bool CompleteFileCoverage()
        {
            if (Field<object?>("sourceReview") is not { } review) return false;
            var type = review.GetType();
            if (type.GetProperty("Updating", Members)!.GetValue(review) is not false
                || type.GetProperty("IncompleteCoverage", Members)!.GetValue(review) is not false
                || type.GetProperty("Snapshot", Members)!.GetValue(review) is not { } snapshot) return false;
            return snapshot.GetType().GetProperty("Task", Members)!.GetValue(snapshot) is Task { IsCompletedSuccessfully: true }
                && Field<TextBlock>("SourceReviewLabel").Text.Contains('/');
        }
        async Task Ready(Func<bool> predicate)
        {
            var until = Stopwatch.StartNew();
            while (!predicate() && until.Elapsed < TimeSpan.FromMinutes(8)) await Task.Delay(10);
            if (!predicate()) throw new TimeoutException(Field<TextBlock>("StatusText").Text);
            await Dispatcher.CurrentDispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        }
        window.Width = 1200;
        window.Height = 760;
        WindowType.GetField("previewUnavailable", Members)!.SetValue(window, true);
        object result;
        Action? verifyHeldAfterClose = null;
        try
        {
            using var events = new Timings();
            var fingerprints = new ConcurrentQueue<PhaseRow>();
            using var fingerprintListener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Flow.AnnotationEvidence",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity => fingerprints.Enqueue(new(activity.OperationName, activity.Duration.TotalMilliseconds, 0))
            };
            if (Detailed) ActivitySource.AddActivityListener(fingerprintListener);
            var begin = Stopwatch.GetTimestamp();
            var allocatedStart = GC.GetTotalAllocatedBytes(true);
            var projectPath = Path.Combine(root, "Synthetic.csproj");
            await (Task)Call("ChangeProjectAsync", projectPath, new ProjectOptions("Release", "net9.0"), null, false, false)!;
            var session = Field<ProjectSession>("project");
            var fileStart = Stopwatch.GetTimestamp();
            Field<ListBox>("FilesBox").SelectedItem = session.Files.Single(f => f.Path.Equals(file, StringComparison.OrdinalIgnoreCase));
            await Ready(() => !Field<bool>("busy") && CompleteFileCoverage());
            var openMs = Stopwatch.GetElapsedTime(fileStart).TotalMilliseconds;
            var picker = Field<ListBox>("MethodsBox");
            if (saving) picker.SelectedItem = picker.Items.Cast<MethodEntry>().Single(e => e.Name == methodName);
            await Ready(() => !Field<bool>("busy") && Field<MethodEntry?>("method")?.Name == methodName
                && Field<TextBlock>("DiagramReviewLabel").Text.Contains('/'));
            var graph = Field<FlowDiagram>("diagram");
            var expectedSlice = kind switch
            {
                "csharp" or "small" => "Trace(0, \"negative\")",
                "razor" => "alert(\"alternate action\")",
                _ => "fixtureSink(0, \"alternate\")"
            };
            var document = Field<TextEditor>("Editor").Document;
            var node = graph.Nodes.Single(n => n.Kind == NodeKind.Call && n.IsReachable && n.Source is { Length: > 0 } s &&
                document.GetText(s.Offset, s.Length) == expectedSlice);
            var range = node.Source!;
            var evidence = new ObservedRoot(fixture.Sha256, methodName, range.Offset, range.Length, node.Kind.ToString(),
                document.GetText(range.Offset, range.Length));
            var actionMs = 0d;
            if (saving)
            {
                var markStart = Stopwatch.GetTimestamp();
                Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id = node.Id, action = "mark" }));
                await Ready(() => !Field<TextBlock>("DiagramReviewLabel").Text.Contains(" 0/") &&
                    Field<TextBlock>("DiagramReviewLabel").Text.Contains('/') && CompleteFileCoverage()
                    && !Field<TextBlock>("SourceReviewLabel").Text.Contains(" 0/"));
                actionMs = Stopwatch.GetElapsedTime(markStart).TotalMilliseconds;
                File.WriteAllText(receiptPath, JsonSerializer.Serialize(evidence));
            }
            else if (JsonSerializer.Deserialize<ObservedRoot>(File.ReadAllBytes(receiptPath)) != evidence)
                throw new InvalidDataException("Restored selection has a different source witness.");
            var key = (string)WindowType.GetProperty("AnnotationKey", Members)!.GetValue(window)!;
            if (operation == "reopen-held")
            {
                if (kind != "razor") throw new ArgumentException("The incomplete-context control uses the original Razor Page.");
                var history = Field<Dictionary<string, NodeAnnotations>>("annotationHistory");
                var live = history.GetValueOrDefault(key) ?? new();
                var review = Field<object>("sourceReview");
                var restored = (System.Collections.IDictionary)review.GetType().GetProperty("Restored", Members)!.GetValue(review)!;
                var observation = restored[Field<MethodEntry>("method").Id] ?? throw new InvalidDataException("No restoration decision.");
                var reasons = (Dictionary<string, int>)observation.GetType().GetProperty("LocalOutcomes", Members)!.GetValue(observation)!;
                var fileLabel = Field<TextBlock>("SourceReviewLabel").Text;
                var diagramLabel = Field<TextBlock>("DiagramReviewLabel").Text;
                if (live.Marked.Count != 0 || live.GrayRoots.Count != 0 || reasons.GetValueOrDefault("Insufficient") == 0
                    || !fileLabel.Contains(" 0/") || !diagramLabel.Contains(" 0/"))
                    throw new InvalidDataException("An incomplete Page context must preserve a pending root with zero verified coverage.");
                var state = Directory.EnumerateFiles(Path.Combine(data, "file-states", "v2"), "*.json").Single();
                string EvidenceRecord()
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(state));
                    var record = doc.RootElement.GetProperty("Diagrams").EnumerateObject().Select(p => p.Value).Single(d =>
                        d.GetProperty("Owner").GetProperty("Signature").GetString() == methodName &&
                        d.GetProperty("Marked").EnumerateArray().Any(id => id.GetString() == node.Id));
                    if (record.GetProperty("Scope").GetProperty("Complete").GetBoolean() || record.GetProperty("Partial").GetBoolean()
                        || record.GetProperty("Vertices").GetArrayLength() == 0 || record.GetProperty("Edges").GetArrayLength() == 0)
                        throw new InvalidDataException("Missing original dependency and graph evidence.");
                    return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(record.GetRawText())));
                }
                var before = EvidenceRecord();
                verifyHeldAfterClose = () =>
                {
                    var after = EvidenceRecord();
                    if (before != after) throw new InvalidDataException("The held root or its original graph changed on close.");
                    Console.WriteLine(JsonSerializer.Serialize(new { operation, evidence, reasons, fileLabel, diagramLabel, before, after,
                        stateSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(state))),
                        productVersion = WindowType.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                        productSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(WindowType.Assembly.Location))) }));
                };
                return;
            }
            if (!Field<Dictionary<string,NodeAnnotations>>("annotationHistory").TryGetValue(key, out var roots) ||
                !roots.Marked.SetEquals([node.Id]) || roots.GrayRoots.Count != 0)
                throw new InvalidDataException("The saved explicit mark did not survive reopening.");
            var footer = Field<TextBlock>("DiagramReviewLabel").Text;
            var fileCoverage = Field<TextBlock>("SourceReviewLabel").Text;
            var allocatedBeforeWarm = GC.GetTotalAllocatedBytes(true);
            var phasesBeforeWarm = events.Rows.Count;
            var fingerprintsBeforeWarm = fingerprints.Count;
            var warm = new List<double>();
            var destinations = new List<object>();
            for (var i = 0; i < 6; i++)
            {
                var click = Stopwatch.GetTimestamp();
                Field<Button>("NextUnannotatedButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Ready(() => !Field<bool>("busy"));
                warm.Add(Stopwatch.GetElapsedTime(click).TotalMilliseconds);
                var editor = Field<TextEditor>("Editor");
                destinations.Add(new { entry = Field<MethodEntry?>("method")?.Signature, node = Field<FlowNode?>("selectedNode")?.Id,
                    offset = editor.SelectionStart, length = editor.SelectionLength });
            }
            var allocatedEnd = GC.GetTotalAllocatedBytes(true);
            var warmPhaseRows = events.Rows.Skip(phasesBeforeWarm).ToArray();
            var warmFingerprintRows = fingerprints.Skip(fingerprintsBeforeWarm).ToArray();
            double? clearAndPaintMs = null;
            if (!saving)
            {
                picker.SelectedItem = picker.Items.Cast<MethodEntry>().Single(e => e.Name == methodName);
                await Ready(() => !Field<bool>("busy") && Field<MethodEntry?>("method")?.Name == methodName);
                if ((string)WindowType.GetProperty("AnnotationKey", Members)!.GetValue(window)! != key)
                    throw new InvalidDataException("Warm navigation did not return to the saved diagram.");
                var clearStart = Stopwatch.GetTimestamp();
                Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id = node.Id, action = "clear" }));
                await Ready(() => CompleteFileCoverage()
                    && Field<TextBlock>("DiagramReviewLabel").Text.Contains(" 0/"));
                clearAndPaintMs = Stopwatch.GetElapsedTime(clearStart).TotalMilliseconds;
                if (Field<Dictionary<string, NodeAnnotations>>("annotationHistory").TryGetValue(key, out var cleared)
                    && (cleared.Marked.Count != 0 || cleared.GrayRoots.Count != 0))
                    throw new InvalidDataException("Clear left explicit roots in the sampled diagram.");
            }
            var product = WindowType.Assembly;
            var files = Directory.EnumerateFiles(data, "*.json", SearchOption.AllDirectories)
                .Where(p => p != receiptPath && !p.Contains("webview", StringComparison.OrdinalIgnoreCase))
                .Select(p => new { path = Path.GetRelativePath(data, p), bytes = new FileInfo(p).Length }).ToArray();
            object[] Costs(IEnumerable<PhaseRow> phases) => phases.Where(p => p.Phase.StartsWith("annotation-migration-", StringComparison.Ordinal))
                .GroupBy(p => p.Phase).Select(g => new { phase = g.Key, calls = g.Count(), totalMs = g.Sum(p => p.Milliseconds) }).ToArray();
            result = new { kind, operation, detailed = Detailed, fixture.Lines, fixture.Sha256, projectAndFileMs = Stopwatch.GetElapsedTime(begin, fileStart).TotalMilliseconds + openMs,
                fileAndCoverageMs = openMs, saveAndPaintMs = actionMs, clearAndPaintMs, evidence, footer, fileCoverage, warmMs = warm, destinations,
                allocatedBeforeWarm = allocatedBeforeWarm - allocatedStart, warmAllocated = allocatedEnd - allocatedBeforeWarm,
                retainedManagedBytes = GC.GetTotalMemory(true), storage = files, coldMigration = Costs(events.Rows.Take(phasesBeforeWarm)),
                warmMigration = Costs(warmPhaseRows), runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                coldFingerprints = fingerprints.Take(fingerprintsBeforeWarm).ToArray(), warmFingerprints = warmFingerprintRows,
                productVersion = product.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                probeSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(Program).Assembly.Location))),
                productSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(product.Location))) };
            // The warm jumps can leave a different entry open. Save the marked entry as the
            // last diagram so a fresh process exercises automatic file and diagram restoration.
            if (saving)
            {
                picker.SelectedItem = picker.Items.Cast<MethodEntry>().Single(e => e.Name == methodName);
                await Ready(() => !Field<bool>("busy") && Field<MethodEntry?>("method")?.Name == methodName);
            }
        }
        finally
        {
            window.Close();
            verifyHeldAfterClose?.Invoke();
        }
        Console.WriteLine(JsonSerializer.Serialize(result));
    }

    private sealed record ObservedRoot(string SourceHash, string Method, int Offset, int Length, string Kind, string Slice);
}
