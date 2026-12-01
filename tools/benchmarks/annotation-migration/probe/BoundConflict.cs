using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;
using ICSharpCode.AvalonEdit;

internal static class BoundConflict
{
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    public static async Task RunAsync(string stage, string input, string output, string seeds, string commit)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = typeof(MainWindow);
        var window = new MainWindow();
        var old = stage.StartsWith("old-", StringComparison.Ordinal);
        var phase = stage[(stage.IndexOf("bound-", StringComparison.Ordinal) + 6)..];
        var pending = phase.StartsWith("queue-", StringComparison.Ordinal);
        var dual = phase.StartsWith("dual-", StringComparison.Ordinal);
        var a = Path.Combine(seeds, "A.json");
        var b = Path.Combine(seeds, "B.json");
        var projectPath = Path.Combine(input, "Synthetic.csproj");
        var products = new[] { type.Assembly, typeof(ProjectSession).Assembly, typeof(NodeAnnotations).Assembly,
            typeof(Flow.Mermaid.MermaidWriter).Assembly }.Select(p => new { name = Path.GetFileName(p.Location),
                version = FileVersionInfo.GetVersionInfo(p.Location).ProductVersion, sha256 = Hash(p.Location) }).ToArray();
        if (products.Any(p => p.version?.EndsWith(commit, StringComparison.Ordinal) != true)) throw new InvalidDataException("Wrong product pin.");
        type.GetField("previewUnavailable", flags)!.SetValue(window, true);
        window.Width = 1100;
        window.Height = 800;
        ManualConfirmation.ShowOwner(window);
        var rows = new List<object>();
        try
        {
            await (Task)Call("ChangeProjectAsync", projectPath, new ProjectOptions("Release", "net9.0"), null, false, false)!;
            var project = Field<ProjectSession>("project");
            var file = project.Files.Single(f => f.Path == Path.Combine(input, "Control.cs"));
            var statePath = (string)Call("GetFileStatePath", file)!;
            if (phase == "bind")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
                File.Copy(a, statePath);
                if (File.Exists(statePath + ".v1-proof.json")) throw new InvalidDataException("A must use bare exact-v1 compatibility.");
            }
            if (phase == "stale" || dual)
            {
                var prior = phase == "stale" ? "bind" : phase.Replace("dual-", "queue-", StringComparison.Ordinal);
                ClearRestart.CopyV2(Path.Combine(seeds, prior, "profile", "file-states", "v2"), Path.Combine(Path.GetDirectoryName(statePath)!, "v2"));
            }
            Field<ListBox>("FilesBox").SelectedItem = file;
            await Program.Wait(() => Field<ProjectFile?>("currentFile") == file && !Field<bool>("busy"), "open Control.cs");
            var methods = Field<ListBox>("MethodsBox");
            var entry = methods.Items.Cast<MethodEntry>().Single(e => e.Name == "Review");
            methods.SelectedItem = entry;
            await Program.Wait(() => Field<MethodEntry?>("method") == entry && !Field<bool>("busy"), "select Review");
            if (!old && !pending) await Published();
            var source = File.ReadAllText(file.Path);
            var offset = source.IndexOf("audit();", StringComparison.Ordinal);
            var graph = Field<FlowDiagram>("diagram");
            var audit = graph.Nodes.Single(n => n.Kind == NodeKind.Call && n.Source?.Offset == offset && n.Source.Length == 7);
            var key = (string)type.GetProperty("AnnotationKey", flags)!.GetValue(window)!;
            var history = Field<Dictionary<string, NodeAnnotations>>("annotationHistory");
            string? acceptedGray = null;
            if (old)
            {
                Change(phase == "mark" ? "mark" : "gray");
                File.Copy(statePath, Path.Combine(output, "file-state.json"));
                if (phase == "mark") File.Copy(statePath, Path.Combine(output, "A.json"));
                else
                {
                    var export = Path.Combine(output, "B.json");
                    var dto = type.GetNestedType("AnnotationFile", BindingFlags.NonPublic)!;
                    var value = Activator.CreateInstance(dto, 1, key, history[key]);
                    File.WriteAllText(export, JsonSerializer.Serialize(value, dto, Format));
                    LegacyProof.Capture(export, Hash(export), commit, key, projectPath, project, file, entry,
                        Field<SourceFile>("source"), null, null, Field<CallExclusions>("excludedCalls"));
                }
                rows.Add(new { key, audit = audit.Id, offset, mark = history[key].Marked, gray = history[key].GrayRoots });
                Write();
                return;
            }
            var saved = FileViewState.Read(a)!;
            using var exportB = JsonDocument.Parse(File.ReadAllBytes(b));
            var oldKey = saved.Diagram!;
            var oldId = saved.Annotations[oldKey].Marked.Single();
            if (exportB.RootElement.GetProperty("Diagram").GetString() != oldKey ||
                exportB.RootElement.GetProperty("Annotations").GetProperty("GrayRoots")[0].GetString() != oldId ||
                Hash(a) == Hash(b) || !File.Exists(b + ".v1-proof.json") || File.Exists(a + ".v1-proof.json") ||
                (pending ? key == oldKey : key != oldKey || oldId != audit.Id))
                throw new InvalidDataException("The fixture requires distinct historical originals, coincident ID/key at A and B, and a different graph at C.");
            if (pending)
            {
                var order = phase == "queue-forward" ? new[] { a, b } : new[] { b, a };
                foreach (var path in order) await Import(path);
                Check("both originals retained while source graph C is open", false, false, null, null);
            }
            else if (dual) Check("both eligible opposite colors conflict", false, false, "Conflict", "Conflict");
            else if (phase == "bind") Check("A historical mark bound on input A", true, false, "Applied", null);
            else if (phase == "stale")
            {
                Check("A bound mark held on input B", false, false, "InputMismatch", null);
                await Import(b);
                Check("eligible B gray despite stale A mark", false, true, "InputMismatch", "Applied");
                await Import(b);
                Check("unchanged represented B gray remains applied", false, true, "InputMismatch", "Applied");
                Change("mark");
                await Import(b);
                Check("explicit current mark wins", true, false, "InputMismatch", "Conflict");
                Change("clear");
                await Import(b);
                Check("explicit clear survives both retained originals", false, false, "InputMismatch", "Conflict");
            }
            else throw new ArgumentException(stage);
            Write();

            async Task Published()
            {
                var review = Field<object>("sourceReview");
                await Program.Wait(() => ((IDictionary)review.GetType().GetProperty("Restored")!.GetValue(review)!).Contains(entry.Id)
                    && !(bool)review.GetType().GetProperty("Updating")!.GetValue(review)!, "publish historical review");
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }
            void Change(string action) => Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id = audit.Id, action }));
            async Task Import(string path)
            {
                var status = Field<TextBlock>("StatusText");
                status.Text = "";
                Call("ImportAnnotationsFromFile", key, path);
                await Program.Wait(() => status.Text.StartsWith("注釈の読込結果", StringComparison.Ordinal), "import " + Path.GetFileName(path));
                await Published();
            }
            void Check(string label, bool mark, bool gray, string? expectA, string? expectB)
            {
                if (!(bool)Call("SaveFileState")!) throw new IOException("Could not commit observed receipts.");
                var journal = Path.Combine(Path.GetDirectoryName(statePath)!, "v2", Path.GetFileName(statePath));
                var checkpoint = $"checkpoint-{rows.Count + 1}.json";
                File.Copy(journal, Path.Combine(output, checkpoint));
                using var document = JsonDocument.Parse(File.ReadAllBytes(journal));
                var receipts = document.RootElement.GetProperty("Receipts").EnumerateObject().Select(p => p.Value)
                    .Where(r => r.GetProperty("Node").GetString() == oldId && r.GetProperty("Diagram").GetString() == oldKey)
                    .ToDictionary(r => r.GetProperty("OriginalHash").GetString()! + r.GetProperty("Kind").GetString(), r => r.Clone());
                var ar = receipts.GetValueOrDefault(Hash(a) + "Mark");
                var br = receipts.GetValueOrDefault(Hash(b) + "Gray");
                string? Value(JsonElement r, string name) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out var value) ? value.GetString() : null;
                var at = Value(ar, "AppliedTarget");
                var ad = Value(ar, "Disposition");
                var bd = Value(br, "Disposition");
                var bt = Value(br, "AppliedTarget");
                var roots = history.GetValueOrDefault(key) ?? new();
                var editor = Field<TextEditor>("Editor");
                var view = editor.TextArea.TextView;
                view.Redraw();
                editor.UpdateLayout();
                view.EnsureVisualLines();
                var line = view.GetVisualLine(editor.Document.GetLineByOffset(offset).LineNumber)!;
                var column = line.GetVisualColumn(offset - line.FirstDocumentLine.Offset);
                var element = line.Elements.Single(e => e.VisualColumn <= column && column < e.VisualColumn + e.VisualLength);
                var brush = (element.TextRunProperties.BackgroundBrush as SolidColorBrush)?.Color.ToString();
                var diagramCount = Field<TextBlock>("DiagramReviewLabel").Text;
                var fileCount = Field<TextBlock>("SourceReviewLabel").Text;
                var passed = roots.Marked.SetEquals(mark ? [audit.Id] : []) && roots.GrayRoots.SetEquals(gray ? [audit.Id] : []) &&
                    (expectA == null || ad == expectA) && (expectB == null || bd == expectB) &&
                    (expectA is not ("Applied" or "InputMismatch") || at?.Length == 64) &&
                    (expectB != "Applied" || bt?.Length == 64 && bt != at && (acceptedGray is null || bt == acceptedGray)) &&
                    (brush is "#FF60471A" or "#FFFFE5A1") == mark && (brush is "#FF454953" or "#FFD3D6DD") == gray &&
                    (pending || diagramCount == $"確認済み {(mark || gray ? 1 : 0)}/1" &&
                        fileCount.StartsWith($"確認済み {(mark || gray ? 1 : 0)}/1", StringComparison.Ordinal));
                var row = new { label, passed, key, audit = audit.Id, offset, aDisposition = ad, aAppliedTarget = at,
                    bDisposition = bd, bAppliedTarget = bt, mark = roots.Marked.ToArray(),
                    gray = roots.GrayRoots.ToArray(), brush, diagramCount, fileCount, checkpoint, journalSha256 = Hash(journal) };
                rows.Add(row);
                if (expectB == "Applied" && passed) acceptedGray ??= bt;
                Write();
                if (!passed) throw new InvalidDataException(label + " " + JsonSerializer.Serialize(row));
            }
            void Write() => File.WriteAllText(Path.Combine(output, "observed.json"), JsonSerializer.Serialize(new
            {
                stage, commit, products, probeSha256 = Hash(typeof(BoundConflict).Assembly.Location), inputSha256 = Hash(file.Path),
                aSha256 = File.Exists(a) ? Hash(a) : null, bSha256 = File.Exists(b) ? Hash(b) : null,
                proofSha256 = File.Exists(b + ".v1-proof.json") ? Hash(b + ".v1-proof.json") : null, rows
            }, Format));
        }
        finally { window.Close(); }
        T Field<T>(string name) => (T)type.GetField(name, flags)!.GetValue(window)!;
        object? Call(string name, params object?[] args) => type.GetMethod(name, flags)!.Invoke(window, args);
    }
}
