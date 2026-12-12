using System.Windows;
using System.Windows.Controls;
using Flow.Mermaid;
using Flow.Model;
using Microsoft.Web.WebView2.Wpf;

namespace Flow.Desktop;

internal sealed class ReviewSnapshotWindow : Window
{
    public ReviewSnapshotWindow(Window owner, string signature, FlowDiagram graph, NodeAnnotations annotations, bool light)
    {
        Owner = owner;
        Title = "前回の図（保存時点・読み取り専用）";
        Width = 920;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel();
        var caption = new TextBlock
        {
            Text = "前回の図（現在のソースには移動しません）  ·  " + signature,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12)
        };
        DockPanel.SetDock(caption, Dock.Top);
        root.Children.Add(caption);
        var web = new WebView2CompositionControl();
        root.Children.Add(web);
        Content = root;
        var preview = new PreviewHost(web);
        var life = new CancellationTokenSource();
        bool closed = false;
        Closed += (_, _) =>
        {
            closed = true;
            life.Cancel();
            preview.Close();
            life.Dispose();
        };
        preview.Message += (type, _, version) =>
        {
            if (!closed && type == "rendered" && version == 1)
                preview.Send(new { type = "annotations", marked = annotations.VisibleMarks(graph),
                    gray = annotations.GrayNodes(graph), explicitMarks = annotations.Marked, grayRoots = annotations.GrayRoots });
            else if (!closed && type is "error" or "process-error") UseList();
        };
        Loaded += async (_, _) =>
        {
            try
            {
                await preview.InitializeAsync(life.Token);
                if (closed) return;
                string? mermaid = graph.Nodes.Count <= 500 && graph.Edges.Count <= 1000
                    ? MermaidWriter.Write(graph, light, includeSourceLines: false) : null;
                preview.Send(new
                {
                    type = "render", version = 1, diagramRevision = 1, text = mermaid is { Length: <= 400000 } ? mermaid : null,
                    readOnly = true, theme = light ? "light" : "dark",
                    nodes = graph.Nodes.Select(n => new { id = n.Id, label = n.Label, kind = n.Kind.ToString().ToLowerInvariant(),
                        reachable = n.IsReachable }),
                    edges = graph.Edges.Select(e => new { from = e.From, to = e.To, label = e.Label, reachable = e.IsReachable })
                });
            }
            catch (Exception) { if (!closed) UseList(); }
        };

        void UseList()
        {
            if (!root.Children.Contains(web)) return;
            root.Children.Remove(web);
            caption.Text += "  ·  図を表示できないためマークの一覧を表示します。";
            root.Children.Add(new ListBox
            {
                ItemsSource = graph.Nodes.Where(n => annotations.Marked.Contains(n.Id) || annotations.GrayRoots.Contains(n.Id))
                    .Select(n => (annotations.Marked.Contains(n.Id) ? "● " : "○ ") + n.Label).ToArray()
            });
        }
    }
}
