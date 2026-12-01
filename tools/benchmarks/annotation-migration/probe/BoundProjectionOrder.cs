using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;

internal static class BoundProjectionOrder
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly Type WindowType = typeof(MainWindow);

    internal static async Task RunAsync(string input, string output, string seeds, string commit)
    {
        var assembly = WindowType.Assembly.Location;
        var products = Directory.EnumerateFiles(AppContext.BaseDirectory, "Flow.*.dll").Append(assembly)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal).Select(path => new { name = Path.GetFileName(path),
                version = FileVersionInfo.GetVersionInfo(path).ProductVersion, sha256 = Hash(path) }).ToArray();
        if (products.Any(p => p.version?.EndsWith(commit, StringComparison.Ordinal) != true))
            throw new InvalidDataException("Unexpected product revision.");
        var project = Directory.CreateDirectory(Path.Combine(output, "project")).FullName;
        foreach (var name in new[] { "NuGet.Config", "Synthetic.csproj" }) File.Copy(Path.Combine(input, name), Path.Combine(project, name));
        File.Copy(Path.GetFullPath("../../../../global.json", input), Path.Combine(project, "global.json"));
        var template = File.ReadAllText(Path.Combine(input, "Control.cs"));
        var originals = new Dictionary<string, string>();
        foreach (var (kind, name) in new[] { ("Mark", "A.json"), ("Gray", "B.json") })
        {
            var path = Path.Combine(output, name);
            File.Copy(Path.Combine(seeds, name), path); // Deliberately use the two authentic exact v1s without optional proof.
            originals[kind] = path;
        }
        var observations = new List<object>();
        var failures = 0;
        foreach (var (stale, eligible) in new[] { ("Mark", "Gray"), ("Gray", "Mark") })
        {
            SetInput(stale);
            var bind = await OpenAsync(project, Path.Combine(output, stale + "-seed"));
            var originalHash = Hash(originals[stale]);
            string bound;
            try
            {
                var file = Field<ProjectFile>(bind.Window, "currentFile");
                var loaded = Property(Field<object>(bind.Window, "sourceReview"), "Loaded");
                var scope = Call(bind.Window, "BuildAnnotationScope", file, loaded)!;
                var source = SourceFor(stale);
                if ((string)Property(scope, "InputHash") != Convert.ToHexString(SHA256.HashData(System.Text.Encoding.Unicode.GetBytes(source)))
                    || (string)Property(loaded, "Text") != source || Hash(file.Path) != HashText(source))
                    throw new InvalidDataException("The binding window loaded a different input.");
                var status = Field<TextBlock>(bind.Window, "StatusText");
                status.Text = "";
                Call(bind.Window, "ImportAnnotationsFromFile", bind.Key, originals[stale]);
                await Wait(() => status.Text.StartsWith("注釈の読込結果", StringComparison.Ordinal), "seed import");
                var receipt = Receipt(Property(Field<object>(bind.Window, "annotationFiles"), "State"), originalHash, stale);
                bound = (string)Property(receipt, "AppliedTarget");
                if (bound.Length != 64 || (string)Property(receipt, "Disposition") != "Applied" || Hash(file.Path) != HashText(source))
                    throw new InvalidDataException("The historical receipt was not bound by the product.");
            }
            finally { bind.Window.Close(); }
            SetInput(eligible);
            foreach (var staleFirst in new[] { true, false })
            {
                var run = Path.Combine(output, stale + (staleFirst ? "-first" : "-last"));
                var live = await OpenAsync(project, run);
                try
                {
                    var staged = Directory.CreateDirectory(Path.Combine(run, "staged")).FullName;
                    var path = Path.Combine(staged, Path.GetFileName(bind.Path));
                    ClearRestart.CopyV2(Path.Combine(Path.GetDirectoryName(bind.Path)!, "v2"), Path.Combine(staged, "v2"));
                    File.Copy(originals[eligible], path);
                    var files = Call(live.Window, "OpenAnnotationFiles", path, null)!;
                    var review = Field<object>(live.Window, "sourceReview");
                    review.GetType().GetProperty("SavedRecords")!.SetValue(review, null);
                    var loaded = Property(review, "Loaded");
                    var file = Field<ProjectFile>(live.Window, "currentFile");
                    var entry = Field<MethodEntry>(live.Window, "method");
                    var flow = Activator.CreateInstance(WindowType.GetNestedType("PreparedFlow", Members)!,
                        Field<FlowDiagram>(live.Window, "diagram"), Field<string>(live.Window, "mermaid"))!;
                    var scope = Call(live.Window, "BuildAnnotationScope", file, loaded);
                    var source = SourceFor(eligible);
                    var inputHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.Unicode.GetBytes(source)));
                    var sourcePath = Path.Combine(project, "Control.cs");
                    if ((string)Property(scope!, "InputHash") != inputHash || (string)Property(loaded, "Text") != source ||
                        Hash(sourcePath) != HashText(source)) throw new InvalidDataException("Loaded source differs from the frozen input.");
                    var owner = Call(live.Window, "BuildAnnotationOwner", loaded, entry);
                    var records = Call(live.Window, "Records", review, files);
                    var projection = Call(live.Window, "PrepareProjection", files, scope, owner, loaded, entry, flow,
                        live.Key, file.Label, Field<object>(live.Window, "excludedCalls"), records, CancellationToken.None)!;
                    var list = (IList)Property(projection, "Decisions");
                    var nodes = list.Cast<object>().ToArray();
                    var incomingHash = Hash(originals[eligible]);
                    var competing = nodes.Where(row => Get(row, "Original") is string hash && (hash == originalHash || hash == incomingHash)
                        && Property(Property(row, "Decision"), "Kind").ToString() != "Selection").ToArray();
                    if (competing.Length != 2 || competing.Any(row =>
                        (string?)Get(Property(row, "Decision"), "NewId") != live.Audit ||
                        Property(Property(row, "Decision"), "Disposition").ToString() != "Applied"))
                        throw new InvalidDataException("Expected two genuine prepared exact-key root candidates.");
                    var ordered = competing.OrderBy(row => (string)Property(row, "Original") == originalHash ? !staleFirst : staleFirst).ToArray();
                    list.Clear();
                    foreach (var item in nodes.Except(competing).Concat(ordered)) list.Add(item);
                    Call(live.Window, "PublishProjection", files, review, entry, live.Key, projection);
                    var roots = Field<Dictionary<string, NodeAnnotations>>(live.Window, "annotationHistory").GetValueOrDefault(live.Key) ?? new();
                    var state = Property(files, "State");
                    var rejected = Receipt(state, originalHash, stale);
                    var accepted = Receipt(state, incomingHash, eligible);
                    var refusedStatus = Property(rejected, "Disposition").ToString();
                    var allowedStatus = Property(accepted, "Disposition").ToString();
                    var prior = Get(rejected, "AppliedTarget") as string;
                    var current = Get(accepted, "AppliedTarget") as string;
                    var passed = roots.Marked.SetEquals(eligible == "Mark" ? [live.Audit] : [])
                        && roots.GrayRoots.SetEquals(eligible == "Gray" ? [live.Audit] : []) && refusedStatus == "InputMismatch"
                        && allowedStatus == "Applied" && bound == prior && current is { Length: 64 } && current != bound;
                    if (Hash(sourcePath) != HashText(source)) throw new InvalidDataException("Source changed during publication.");
                    observations.Add(new { stale, eligible, staleFirst, preparedOrder = ordered.Select(r => Property(Property(r, "Decision"), "Kind").ToString()),
                        live.Key, live.Audit, inputHash, bound, prior, current, refusedStatus, allowedStatus, marked = roots.Marked, gray = roots.GrayRoots, passed });
                    if (!passed) failures++;
                }
                finally { live.Window.Close(); }
            }
        }
        var report = new { commit, products, probeSha256 = Hash(typeof(BoundProjectionOrder).Assembly.Location),
            sourceAFileSha256 = HashText(SourceFor("Mark")), sourceBFileSha256 = HashText(SourceFor("Gray")), historicalMark = Hash(originals["Mark"]),
            historicalGray = Hash(originals["Gray"]), cases = observations };
        File.WriteAllText(Path.Combine(output, "observed.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        if (failures != 0) throw new InvalidDataException($"Eligible opposite root was suppressed in {failures}/4 publication permutations.");

        string SourceFor(string kind) => template + $"\nstatic class BoundInput {{ public const int Hidden = {(kind == "Mark" ? 101 : 202)}; }}\n";
        void SetInput(string kind) => File.WriteAllText(Path.Combine(project, "Control.cs"), SourceFor(kind));
    }

    private static async Task<(MainWindow Window, string Path, string Key, string Audit)> OpenAsync(string project, string run)
    {
        IsolatedViewer.Redirect(Path.Combine(run, "profile"));
        var window = new MainWindow();
        try
        {
            WindowType.GetField("previewUnavailable", Members)!.SetValue(window, true);
            await (Task)Call(window, "ChangeProjectAsync", Path.Combine(project, "Synthetic.csproj"),
                new ProjectOptions("Release", "net9.0"), null, false, false)!;
            var file = Field<ProjectSession>(window, "project").Files.Single(f => f.Path == Path.Combine(project, "Control.cs"));
            Field<ListBox>(window, "FilesBox").SelectedItem = file;
            await Wait(() => !Field<bool>(window, "busy") && Field<ProjectFile?>(window, "currentFile") == file, "open file");
            var methods = Field<ListBox>(window, "MethodsBox");
            var entry = methods.Items.Cast<MethodEntry>().Single(m => m.Name == "Review");
            methods.SelectedItem = entry;
            await Wait(() => !Field<bool>(window, "busy") && Field<MethodEntry?>(window, "method") == entry
                && !(bool)Property(Field<object>(window, "sourceReview"), "Updating"), "open Review");
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var offset = File.ReadAllText(file.Path).IndexOf("audit();", StringComparison.Ordinal);
            var audit = Field<FlowDiagram>(window, "diagram").Nodes.Single(n => n.Source?.Offset == offset && n.Kind == NodeKind.Call).Id;
            return (window, (string)Call(window, "GetFileStatePath", file)!, (string)Property(window, "AnnotationKey"), audit);
        }
        catch { window.Close(); throw; }
    }

    private static object Receipt(object state, string original, string kind) => ((IDictionary)Property(state, "Receipts")).Values.Cast<object>()
        .Single(row => (string)Property(row, "OriginalHash") == original && (string)Property(row, "Kind") == kind);
    private static object? Call(MainWindow window, string name, params object?[] args) =>
        WindowType.GetMethods(Members).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(window, args);
    private static object? Get(object target, string name) => target.GetType().GetProperty(name, Members)!.GetValue(target);
    private static object Property(object target, string name) => Get(target, name) ?? throw new InvalidDataException(name);
    private static T Field<T>(MainWindow window, string name) => (T)WindowType.GetField(name, Members)!.GetValue(window)!;
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    private static async Task Wait(Func<bool> ready, string name)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            if (timer.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException(name);
            await Task.Delay(15);
        }
    }
}
