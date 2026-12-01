using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Flow.Desktop;
using Flow.Model;

internal static class ManualConfirmation
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void ShowOwner(MainWindow window)
    {
        foreach (var name in new[] { "StartPreview", "RestoreProject" })
            window.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod(name, Members)!
                .CreateDelegate(typeof(RoutedEventHandler), window);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.Left = -30000;
        window.Show();
    }

    public static async Task<JsonElement> Confirm(MainWindow window, string key, FlowNode target, string oldId,
        string originalHash, string oldKey)
    {
        var button = (Button)typeof(MainWindow).GetField("AnnotationsButton", Members)!.GetValue(window)!;
        var command = button.ContextMenu.Items.OfType<MenuItem>().Single(item =>
            (item.Header as string)?.StartsWith("旧形式の注釈候補", StringComparison.Ordinal) == true);
        var driver = Choose();
        command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await driver;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var history = (Dictionary<string, NodeAnnotations>)typeof(MainWindow)
            .GetField("annotationHistory", Members)!.GetValue(window)!;
        if (!history.TryGetValue(key, out var roots) || !roots.Marked.SetEquals([target.Id]) || roots.GrayRoots.Count != 0)
            throw new InvalidDataException("Manual confirmation did not apply the single selected explicit mark.");
        var opened = typeof(MainWindow).GetField("annotationFiles", Members)!.GetValue(window)!;
        var store = opened.GetType().GetProperty("Store")!.GetValue(opened)!;
        var path = (string)store.GetType().GetProperty("StatePath")!.GetValue(store)!;
        using var persisted = JsonDocument.Parse(File.ReadAllBytes(path));
        var receipt = persisted.RootElement.GetProperty("Receipts").EnumerateObject().Select(p => p.Value)
            .Single(row => row.GetProperty("OriginalHash").GetString() == originalHash
                && row.GetProperty("Diagram").GetString() == oldKey
                && row.GetProperty("Node").GetString() == oldId && row.GetProperty("Kind").GetString() == "Mark");
        if (receipt.GetProperty("Disposition").GetString() != "Manual" || receipt.GetProperty("Target").GetString() is not { Length: > 0 })
            throw new InvalidDataException("Manual confirmation did not commit a receipt for the original mark.");
        return receipt.Clone();

        async Task Choose()
        {
            var timer = Stopwatch.StartNew();
            Window? dialog;
            while ((dialog = Application.Current.Windows.Cast<Window>().SingleOrDefault(w => w.Owner == window
                && w.Title == "旧形式の注釈候補を確認")) is null)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("No legacy confirmation dialog");
                await Task.Delay(10);
            }
            try
            {
                var panel = (DockPanel)dialog.Content;
                var choices = panel.Children.OfType<ComboBox>().Single();
                var details = panel.Children.OfType<TextBox>().Single();
                var accept = panel.Children.OfType<StackPanel>().Single().Children.OfType<Button>()
                    .Single(b => Equals(b.Content, "選んだ注釈を記録"));
                if (choices.SelectedIndex != -1 || accept.IsEnabled || choices.Items.Count != 1)
                    throw new InvalidDataException("Unexpected preselection, hidden return, or duplicate candidate.");
                choices.SelectedIndex = 0;
                var span = target.Source!;
                if (!accept.IsEnabled || !details.Text.Contains($"旧 ID {oldId} → 現在の ID {target.Id}")
                    || !details.Text.Contains($"UTF-16 [{span.Offset}, {span.Offset + span.Length})")
                    || !details.Text.EndsWith("audit()", StringComparison.Ordinal))
                    throw new InvalidDataException("The original and current targets were not presented for review.");
                accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            catch { dialog.Close(); throw; }
        }
    }
}
