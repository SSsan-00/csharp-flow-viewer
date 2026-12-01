using System.Windows;
using System.Windows.Controls;
using Flow.Model;

namespace Flow.Desktop;

public partial class MainWindow
{
    private sealed record LegacyChoice(AnnotationDecision Decision, string Caption, string Details);

    private async void ReviewLegacyAnnotations(object sender, RoutedEventArgs args)
    {
        if (busy || closed || diagram is null) return;
        var graph = diagram;
        var generation = sourceAnnotationVersion;
        var displayed = diagramRevision;
        var revision = annotationRevision;
        var selected = selectedNode;
        var caret = (Editor.CaretOffset, Editor.SelectionStart, Editor.SelectionLength);
        bool Current() => !closed && !busy && ReferenceEquals(graph, diagram) && generation == sourceAnnotationVersion
            && displayed == diagramRevision && revision == annotationRevision && ReferenceEquals(selected, selectedNode)
            && caret == (Editor.CaretOffset, Editor.SelectionStart, Editor.SelectionLength);

        LegacyAnnotationReview? review;
        try { review = await PrepareManualLegacyReviewAsync(); }
        catch (OperationCanceledException) { return; }
        catch (Exception error) when (StorageError(error) || error is Flow.Analysis.ProjectLoadException)
        {
            if (Current()) SetStatus("旧注釈の証拠を読み込めませんでした。処理は保留されています。", attention: true);
            return;
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Legacy annotation review could not analyze the diagram: {0}", error.GetType().Name);
            if (Current()) SetStatus("図の解析を完了できませんでした。旧注釈を保持しています。もう一度お試しください。", attention: true);
            return;
        }
        if (!Current()) return;
        if (review?.Evidence != LegacyEvidenceStatus.Missing)
        {
            SetStatus(review?.Evidence == LegacyEvidenceStatus.Mismatch
                ? "保存時の証拠と現在の入力・解析条件が一致しないため、旧注釈を保留しました。"
                : "この図で手動確認できる旧注釈はありません。");
            return;
        }

        var choices = new List<LegacyChoice>();
        foreach (var d in review.Match.Decisions)
        {
            if (d is not { Disposition: AnnotationDisposition.Insufficient, NewId: { } id }
                || d.Kind == AnnotationRootKind.Selection || !nodes.TryGetValue(id, out var node)
                || node.Source is not { Length: > 0 } span || !IsCurrentSource(span)
                || span.Offset < 0 || span.Offset > Editor.Document.TextLength - span.Length) continue;
            var operation = d.Kind == AnnotationRootKind.Mark ? "マーク" : "グレーアウト";
            var details = $"{currentFile?.Path}\n{method?.Signature}\n" +
                $"旧 ID {d.OldId} → 現在の ID {id}　{node.Kind}　UTF-16 [{span.Offset}, {span.Offset + span.Length})\n\n" +
                Editor.Document.GetText(span.Offset, span.Length);
            choices.Add(new(d, $"{operation}　L{span.Line}　{node.Label}", details));
        }
        if (choices.Count == 0)
        {
            SetStatus("旧図の記録を保持しています。この図で一意に対応する未確認の候補はありません。");
            return;
        }
        var chosen = ChooseLegacyRoot(choices);
        if (chosen is null || !Current()) return;
        var decision = chosen.Decision;
        if (AcceptLegacyRoot(review.OriginalHash, review.OldKey, decision.OldId, decision.Kind, decision.NewId!, "Manual"))
            SetStatus("選んだ処理への注釈を、新しい確認として記録しました。");
    }

    private LegacyChoice? ChooseLegacyRoot(List<LegacyChoice> choices)
    {
        var dialog = new Window { Owner = this, Title = "旧形式の注釈候補を確認", Width = 620, Height = 410,
            MinWidth = 360, MinHeight = 275, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new DockPanel { Margin = new Thickness(12) };
        var note = new TextBlock { Text = "旧図のキーは再現できました。保存時の入力を確認する証拠がありません。" +
            "候補を選び、現在のソースを確認して、新しい注釈として記録できます。", TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(note, Dock.Top);
        panel.Children.Add(note);
        var list = new ComboBox { ItemsSource = choices, DisplayMemberPath = nameof(LegacyChoice.Caption),
            Margin = new Thickness(0, 10, 0, 8), SelectedIndex = -1 };
        DockPanel.SetDock(list, Dock.Top);
        panel.Children.Add(list);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var accept = new Button { Content = "選んだ注釈を記録", IsEnabled = false, Margin = new Thickness(6) };
        var cancel = new Button { Content = "閉じる", IsCancel = true, Margin = new Thickness(6) };
        buttons.Children.Add(accept);
        buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        var details = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(details);
        list.SelectionChanged += (_, _) =>
        {
            var item = list.SelectedItem as LegacyChoice;
            accept.IsEnabled = item is not null;
            details.Text = item?.Details ?? "";
        };
        accept.Click += (_, _) => dialog.DialogResult = true;
        dialog.Content = panel;
        return dialog.ShowDialog() == true ? list.SelectedItem as LegacyChoice : null;
    }
}
