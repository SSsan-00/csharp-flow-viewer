using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Flow.Desktop;
using Flow.Model;
using Microsoft.Web.WebView2.Wpf;

internal static class NativeRestoration
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static T Field<T>(MainWindow window, string name) =>
        (T)typeof(MainWindow).GetField(name, Members)!.GetValue(window)!;

    public static async Task OpenAsync(MainWindow window)
    {
        window.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("RestoreProject", Members)!
            .CreateDelegate(typeof(RoutedEventHandler), window);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -2000;
        window.Top = 0;
        window.Width = 1200;
        window.Height = 760;
        window.Show();
        var start = Stopwatch.StartNew();
        while (!Field<bool>(window, "ready") && start.Elapsed < TimeSpan.FromSeconds(40)) await Task.Delay(35);
        if (!Field<bool>(window, "ready")) throw new TimeoutException(Field<TextBlock>(window, "StatusText").Text);
    }

    public static async Task<object> VerifyAsync(MainWindow window, FlowNode audit, bool marked, bool layoutChanged,
        PreviewViewport original, bool hiddenSelection = false)
    {
        var web = Field<WebView2CompositionControl>(window, "Web").CoreWebView2;
        var id = JsonSerializer.Serialize(audit.Id);
        var script = $$"""
            (() => {
                const graph = document.querySelector('#graph');
                const svg = graph.querySelector('svg');
                const node = [...graph.querySelectorAll('[data-flow-id]')].find(n => n.dataset.flowId === {{id}});
                if (!svg || !node) return null;
                const shape = node.querySelector(':scope > :is(rect, polygon, path, circle):not(.selection-ring), :scope > .label-container > :is(rect, polygon, path, circle)');
                if (!shape) return null;
                const bounds = node.getBoundingClientRect();
                const area = document.querySelector('#viewport').getBoundingClientRect();
                const scene = svg.getBoundingClientRect();
                const matrix = new DOMMatrixReadOnly(getComputedStyle(graph).transform);
                return { selected: graph.querySelector('.selected')?.dataset.flowId ?? null,
                    marked: node.classList.contains('marked'), gray: node.classList.contains('grayed'),
                    stroke: getComputedStyle(shape).stroke, x: matrix.e, y: matrix.f, scale: matrix.a,
                    dx: bounds.left + bounds.width/2 - area.left - area.width/2,
                    dy: bounds.top + bounds.height/2 - area.top - area.height/2,
                    fits: scene.left >= area.left - 1 && scene.top >= area.top - 1 &&
                          scene.right <= area.right + 1 && scene.bottom <= area.bottom + 1 };
            })()
            """;
        var start = Stopwatch.StartNew();
        var payload = "";
        var expectedCount = marked ? "1/1" : "0/1";
        while (start.Elapsed < TimeSpan.FromSeconds(35))
        {
            await Task.Delay(35);
            if (!Field<bool>(window, "rendered")) continue;
            payload = await web.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(5));
            using var document = JsonDocument.Parse(payload);
            var dom = document.RootElement;
            if (dom.ValueKind != JsonValueKind.Object) continue;
            double Number(string field) => dom.GetProperty(field).GetDouble();
            var x = Number("x");
            var y = Number("y");
            var scale = Number("scale");
            var selected = marked && !hiddenSelection;
            var correctLayout = layoutChanged
                ? selected ? Math.Abs(Number("dx")) <= 2 && Math.Abs(Number("dy")) <= 2 : dom.GetProperty("fits").GetBoolean()
                : Math.Abs(x - original.X) <= 1 && Math.Abs(y - original.Y) <= 1 && Math.Abs(scale - original.Scale) < .001;
            var diagramCount = Field<TextBlock>(window, "DiagramReviewLabel");
            var fileCount = Field<TextBlock>(window, "SourceReviewLabel");
            if (dom.GetProperty("selected").GetString() == (selected ? audit.Id : null) &&
                dom.GetProperty("marked").GetBoolean() == marked && !dom.GetProperty("gray").GetBoolean() &&
                (!marked || dom.GetProperty("stroke").GetString() == "rgb(255, 207, 114)") &&
                diagramCount.IsVisible && diagramCount.Text.EndsWith(expectedCount, StringComparison.Ordinal) &&
                fileCount.Text.Contains(marked ? " 1/" : " 0/", StringComparison.Ordinal) && correctLayout)
                return new { dom = dom.Clone(), diagram = diagramCount.Text, file = fileCount.Text, runtime = web.Environment.BrowserVersionString };
        }
        throw new InvalidOperationException($"SVG restore {audit.Id} (mark={marked}, layoutChanged={layoutChanged}): {payload}; " +
            Field<TextBlock>(window, "DiagramReviewLabel").Text + ", " + Field<TextBlock>(window, "SourceReviewLabel").Text);
    }
}
