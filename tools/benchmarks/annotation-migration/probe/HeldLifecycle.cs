using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;

internal static class HeldLifecycle
{
    internal static async Task RunAsync(string stage, string input, string output, string seeds, string commit)
    {
        var create = stage == "candidate-held-create";
        var edit = stage == "candidate-held-edit";
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var type = typeof(MainWindow);
        var product = type.Assembly.Location;
        if (FileVersionInfo.GetVersionInfo(product).ProductVersion?.EndsWith(commit, StringComparison.Ordinal) != true)
            throw new InvalidDataException("Unexpected product build for held-root test.");
        var currentV2 = Path.Combine(output, "profile", "file-states", "v2");
        if (!create)
            Program.CopyStateFiles(Path.Combine(seeds, "profile", "file-states", "v2"), currentV2);
        var window = new MainWindow();
        foreach (var startup in new[] { "StartPreview", "RestoreProject" })
            window.Loaded -= (RoutedEventHandler)type.GetMethod(startup, flags)!.CreateDelegate(typeof(RoutedEventHandler), window);
        type.GetField("previewUnavailable", flags)!.SetValue(window, true);
        window.Show();
        string first, second, statePath, signature, fileCount, diagramCount;
        bool partial;
        var projectPath = Path.Combine(input, "Synthetic.csproj");
        try
        {
            await (Task)Call("ChangeProjectAsync", projectPath, new ProjectOptions("Release", "net9.0"), null, false, false)!;
            var file = Field<ProjectSession>("project").Files.Single(f => f.Path == Path.Combine(input, "Pages", "Review.cshtml"));
            Field<ListBox>("FilesBox").SelectedItem = file;
            await Program.Wait(() => !Field<bool>("busy") && Field<ProjectFile?>("currentFile") == file, "open partial Razor file");
            var methods = Field<ListBox>("MethodsBox");
            var entry = methods.Items.Cast<MethodEntry>().Single(m => m.Name == "Review");
            methods.SelectedItem = entry;
            await Program.Wait(() => !Field<bool>("busy") && Field<MethodEntry?>("method") == entry, "open recovered function");
            var review = Field<object>("sourceReview");
            await Program.Wait(() => review.GetType().GetProperty("Snapshot")!.GetValue(review) is { } work
                && ((Task)work.GetType().GetProperty("Task")!.GetValue(work)!).IsCompletedSuccessfully
                && !(bool)review.GetType().GetProperty("Updating")!.GetValue(review)!, "publish held-root review");
            var graph = Field<FlowDiagram>("diagram");
            var text = File.ReadAllText(file.Path);
            string Id(string call) => graph.Nodes.Single(n => n.Kind == NodeKind.Call
                && n.Source?.Offset == text.IndexOf(call + ";", StringComparison.Ordinal) && n.Source.Length == call.Length).Id;
            first = Id("firstCheck()");
            second = Id("secondCheck()");
            partial = graph.IsPartial;
            if (!partial) throw new InvalidDataException("The malformed script must produce a partial graph.");
            signature = entry.Signature;
            var key = (string)type.GetProperty("AnnotationKey", flags)!.GetValue(window)!;
            var history = Field<Dictionary<string, NodeAnnotations>>("annotationHistory");
            var visible = history.GetValueOrDefault(key) ?? new();
            var entries = (IDictionary)review.GetType().GetProperty("Entries")!.GetValue(review)!;
            var row = entries[entry.Id]!;
            var sites = row.GetType().GetProperty("Sites")!.GetValue(row)!;
            var confirmed = ((IDictionary)sites.GetType().GetProperty("Reviewed")!.GetValue(sites)!).Count;
            if (confirmed != 0 || visible.Marked.Count != 0 || visible.GrayRoots.Count != 0)
                throw new InvalidDataException("An unverified stored root colored the recovered diagram.");
            fileCount = Field<TextBlock>("SourceReviewLabel").Text;
            diagramCount = Field<TextBlock>("DiagramReviewLabel").Text;
            if (create || edit)
            {
                var id = create ? first : second;
                var action = create ? "mark" : "gray";
                Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id, action }));
                var changed = history.GetValueOrDefault(key) ?? new();
                if (!(create ? changed.Marked : changed.GrayRoots).SetEquals([id]))
                    throw new InvalidDataException("The independent current user edit was not recorded.");
            }
            statePath = Path.Combine(currentV2, Path.GetFileName((string)Call("GetFileStatePath", file)!));
        }
        finally { window.Close(); } // Exercise the production save on every close, including no-edit closes.

        using var document = JsonDocument.Parse(File.ReadAllBytes(statePath));
        var records = document.RootElement.GetProperty("Diagrams").EnumerateObject()
            .Where(p => p.Value.GetProperty("Owner").GetProperty("Signature").GetString() == signature)
            .Select(p => new
            {
                key = p.Name,
                graph = Evidence(p.Value),
                marked = p.Value.GetProperty("Marked").Deserialize<string[]>()!,
                gray = p.Value.GetProperty("GrayRoots").Deserialize<string[]>()!
            }).ToArray();
        var marks = records.Where(r => r.marked.Contains(first)).ToArray();
        var grays = records.Where(r => r.gray.Contains(second)).ToArray();
        if (marks.Length != 1 || grays.Length != (create ? 0 : 1))
            throw new InvalidDataException($"Lost or duplicated stored roots after close: mark={marks.Length}, gray={grays.Length}.");
        var originalEvidence = create ? marks[0].graph : File.ReadAllText(Path.Combine(seeds, "original-evidence.txt"));
        if (marks[0].graph != originalEvidence || grays.Any(r => r.graph != originalEvidence))
            throw new InvalidDataException("A held raw ID was attached to a different graph.");
        File.WriteAllText(Path.Combine(output, "original-evidence.txt"), originalEvidence);
        if (stage == "candidate-held-repeat")
        {
            using var previous = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(seeds, "observed.json")));
            var before = previous.RootElement.GetProperty("records").EnumerateArray()
                .Select(r => r.GetProperty("key").GetString()).Order().ToArray();
            if (!before.SequenceEqual(records.Select(r => r.key).Order()))
                throw new InvalidDataException("Repeat close accumulated new held evidence.");
        }
        File.WriteAllText(Path.Combine(output, "observed.json"), JsonSerializer.Serialize(new
        {
            stage, commit, productSha256 = Hash(product), sourceSha256 = Hash(Path.Combine(input, "Pages", "Review.cshtml")),
            stateSha256 = Hash(statePath), signature, partial, first, second, fileCount, diagramCount, records
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PASS {stage}: {marks.Length} held mark; {grays.Length} held gray; {records.Length} records.");

        T Field<T>(string name) => (T)type.GetField(name, flags)!.GetValue(window)!;
        object? Call(string name, params object?[] args) => type.GetMethod(name, flags)!.Invoke(window, args);
    }

    private static string Evidence(JsonElement diagram)
    {
        string[] fields = ["AnchorVersion", "Fingerprint", "Scope", "Owner", "Projection", "LayoutHash", "Partial", "Vertices", "Edges"];
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields.Select(diagram.GetProperty))));
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
