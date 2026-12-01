using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows.Controls;
using Flow.Desktop;
using Flow.Model;
using ICSharpCode.AvalonEdit;

internal static class TransferChecks
{
    // The probe also builds against pre-63: only the WPF entry point names are version-specific.
    internal static async Task VerifyAsync(MainWindow window, string scratchDirectory)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var type = window.GetType();
        object? Read(string field) => type.GetField(field, members)!.GetValue(window);
        void Set(string field, object? value) => type.GetField(field, members)!.SetValue(window, value);
        void Call(string name, params object[] args) => type.GetMethod(name, members)!.Invoke(window, args);
        var key = (string)type.GetProperty("AnnotationKey", members)!.GetValue(window)!;
        var graph = (FlowDiagram)Read("diagram")!;
        var audit = graph.Nodes.Single(node => node.Kind == NodeKind.Call && node.Label.Contains("audit", StringComparison.OrdinalIgnoreCase));
        var editor = (TextEditor)Read("Editor")!;
        var list = (ListBox)Read("NodesBox")!;
        var status = (TextBlock)Read("StatusText")!;
        var history = (Dictionary<string, NodeAnnotations>)Read("annotationHistory")!;
        var location = (editor.CaretOffset, editor.SelectionStart, editor.SelectionLength);
        var selected = Path.Combine(scratchDirectory, "selected-only.json");
        var position = Path.Combine(scratchDirectory, "viewport-only.json");

        Call("SelectNode", audit, false);
        Set("viewport", null);
        Call("ExportAnnotationsToFile", key, selected);
        CheckFile(selected, audit.Id, hasViewport: false);
        Call("SelectNode", graph.Nodes.First(node => node.Id != audit.Id), false);
        await Import(selected);
        if (Read("selectedNode") is not FlowNode picked || picked.Id != audit.Id
            || !Equals(list.SelectedItem, picked) || Read("viewport") is not null)
            throw new InvalidDataException("Selection-only import did not select the saved row and discard unrelated coordinates.");

        var expected = new PreviewViewport(83, -24, .61);
        Set("selectedNode", null);
        Set("viewport", expected);
        Call("ExportAnnotationsToFile", key, position);
        CheckFile(position, null, hasViewport: true);
        Set("viewport", new PreviewViewport(1, 2, .25));
        await Import(position);
        if (!Equals(Read("viewport"), expected) || Read("selectedNode") is not null)
            throw new InvalidDataException("Viewport-only import failed.");
        if (history.GetValueOrDefault(key) is { } roots && (roots.Marked.Count != 0 || roots.GrayRoots.Count != 0)
            || location != (editor.CaretOffset, editor.SelectionStart, editor.SelectionLength))
            throw new InvalidDataException("An independent view import changed the roots or editor selection.");
        Console.WriteLine("PASS v2 selection-only and viewport-only export/import; exact row, caret and roots");

        var legacyPath = (string)Read("fileStatePath")!;
        var statePath = Path.Combine(Path.GetDirectoryName(legacyPath)!, "v2", Path.GetFileName(legacyPath));
        var committed = File.ReadAllBytes(statePath);
        using (var writer = new FileStream(statePath + ".lock", FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose))
        {
            await Import(selected, "注釈を確定できません");
            if (!committed.AsSpan().SequenceEqual(File.ReadAllBytes(statePath))
                || Read("selectedNode") is not null || !Equals(Read("viewport"), expected))
                throw new InvalidDataException("A failed import published the new view or changed the committed envelope.");
        }
        await Import(selected);
        if (Read("selectedNode") is not FlowNode recovered || recovered.Id != audit.Id)
            throw new InvalidDataException("The same import could not be retried after releasing the writer.");
        Console.WriteLine("PASS failed import retains committed bytes and visible view; retry selects the expected node");

        void CheckFile(string file, string? selectedId, bool hasViewport)
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            var saved = document.RootElement.GetProperty("Diagram");
            if (saved.GetProperty("Marked").GetArrayLength() != 0 || saved.GetProperty("GrayRoots").GetArrayLength() != 0
                || saved.GetProperty("Selected").GetString() != selectedId
                || (saved.GetProperty("Viewport").ValueKind == JsonValueKind.Object) != hasViewport)
                throw new InvalidDataException("The exported view does not represent the requested control.");
        }

        async Task Import(string file, string expectedStatus = "注釈の読込結果")
        {
            status.Text = "";
            Call("ImportAnnotationsFromFile", key, file);
            var wait = Stopwatch.StartNew();
            while (!status.Text.StartsWith(expectedStatus, StringComparison.Ordinal))
            {
                if (wait.Elapsed > TimeSpan.FromMinutes(1)) throw new TimeoutException(status.Text);
                await Task.Delay(10);
            }
        }
    }
}
