using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;
using ICSharpCode.AvalonEdit;
using Microsoft.Web.WebView2.Wpf;

internal static class NativeReviewSmoke
{
    private const BindingFlags Member = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const string Fixture = """
        <script>
        function Alpha() { traceA(); traceB(); }
        function Beta() { traceC(); traceD(); }
        $(function() { Alpha(); Beta(); });
        </script>
        """;

    public static async Task RunAsync()
    {
        var window = new MainWindow
        {
            Width = 1200, Height = 760, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -2000, Top = 0
        };
        var type = typeof(MainWindow);
        T Field<T>(string name) => (T)type.GetField(name, Member)!.GetValue(window)!;
        object? Call(string name, params object?[] values) => type.GetMethod(name, Member)!.Invoke(window, values);
        window.Loaded -= (RoutedEventHandler)type.GetMethod("RestoreProject", Member)!
            .CreateDelegate(typeof(RoutedEventHandler), window);
        var editor = Field<TextEditor>("Editor");
        var preview = Field<WebView2CompositionControl>("Web");
        var status = Field<TextBlock>("StatusText");
        var label = Field<TextBlock>("SourceReviewLabel");
        var diagramLabel = Field<TextBlock>("DiagramReviewLabel");
        var methods = Field<ListBox>("MethodsBox");
        try
        {
            window.Show();
            await Until(() => Field<bool>("ready"), "native WebView2 rendered its actual application assets");
            var path = Path.Combine(Path.GetTempPath(), "flow-review-native-" + Guid.NewGuid().ToString("N") + ".cshtml");
            var source = new RazorSourceFile(Fixture, path);
            var loaded = Activator.CreateInstance(type.GetNestedType("LoadedSource", Member)!, [null, source, null, null]);
            Call("ApplyLoadedFile", new ProjectFile(null, "Fixture.cshtml", path), loaded, path + ".json", null);
            type.GetField("fileStatePath", Member)!.SetValue(window, null);
            methods.SelectedItem = source.Entries.Single(entry => entry.Name == "Beta");
            await Until(() => label.Text.Contains('/') && Field<bool>("rendered") && !Field<bool>("busy"), "Beta diagram rendered");
            await Until(() => diagramLabel.Visibility == Visibility.Visible && diagramLabel.IsVisible
                && diagramLabel.Text == "確認済み 0/2", "native diagram header shows the count for Beta only");
            var beta = Field<MethodEntry>("method");
            var reviewed = Field<FlowDiagram>("diagram").Nodes.First(node => node.Kind == NodeKind.Call
                && node.Label.Contains("traceC", StringComparison.Ordinal));
            Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id = reviewed.Id, action = "mark" }));
            await Until(() => label.Text.Contains('/') && !label.Text.StartsWith("確認済み 0/", StringComparison.Ordinal),
                "real annotation updated coverage before the jump");
            await Until(() => diagramLabel.Text == "確認済み 1/2", "marking traceC updated Beta's diagram header");
            editor.Select(0, 0);
            var clickAt = Stopwatch.GetTimestamp();
            Field<Button>("NextUnannotatedButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => !Field<bool>("busy") && Field<bool>("rendered") && Field<MethodEntry>("method").Id != beta.Id,
                "Next crossed from Beta to another diagram and rendered it");
            var renderAckMs = Stopwatch.GetElapsedTime(clickAt).TotalMilliseconds;
            var selected = Field<FlowNode>("selectedNode");
            if (selected.Source!.Offset != editor.SelectionStart || selected.Source.Length != editor.SelectionLength)
                throw new InvalidOperationException("The jump selected a different source span than its diagram node.");
            var watch = Stopwatch.StartNew();
            string? selectedId;
            do
            {
                var payload = await preview.CoreWebView2.ExecuteScriptAsync(
                    "document.querySelector('#graph .selected')?.dataset.flowId ?? null").WaitAsync(TimeSpan.FromSeconds(5));
                selectedId = JsonSerializer.Deserialize<string?>(payload);
                if (selectedId == selected.Id) break;
                await Task.Delay(35);
            } while (watch.Elapsed < TimeSpan.FromSeconds(10));
            if (selectedId != selected.Id) throw new InvalidOperationException("The selected flow node was not delivered to the real WebView2.");
            Console.WriteLine(JsonSerializer.Serialize(new {
                scenario="native-webview2-cross-entry", renderedAckObservedMs=renderAckMs,
                selectedSvgObservedMs=Stopwatch.GetElapsedTime(clickAt).TotalMilliseconds,
                pollIntervalMs=35, runtime=preview.CoreWebView2.Environment.BrowserVersionString
            }));
            Console.WriteLine($"PASS Preview and AvalonEdit agree: {Field<MethodEntry>("method").Name}, {selected.Id}, {editor.SelectionStart}:{editor.SelectionLength}");
            Console.WriteLine($"WebView2 {preview.CoreWebView2.Environment.BrowserVersionString}; coverage {label.Text}");
        }
        finally
        {
            window.Close();
        }

        async Task Until(Func<bool> ready, string description)
        {
            var watch = Stopwatch.StartNew();
            while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(35);
            if (!ready()) throw new InvalidOperationException(description + ": " + status.Text);
            Console.WriteLine("PASS " + description);
        }
    }
}
