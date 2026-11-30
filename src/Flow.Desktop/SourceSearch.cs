using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Search;

namespace Flow.Desktop;

internal static class SourceSearch
{
    public static void Install(TextEditor editor)
    {
        var panel = SearchPanel.Install(editor);
        panel.Loaded += (_, _) =>
        {
            panel.ApplyTemplate();
            if (VisualTreeHelper.GetChildrenCount(panel) > 0 && VisualTreeHelper.GetChild(panel, 0) is Border border)
            {
                Color(border, Border.BackgroundProperty, SystemColors.WindowBrushKey, "PanelBrush");
                Color(border, Border.BorderBrushProperty, SystemColors.WindowTextBrushKey, "BorderBrush");
            }
            if (SearchField(panel) is { } field)
            {
                field.Padding = new Thickness(5, 0, 5, 0);
                field.VerticalContentAlignment = VerticalAlignment.Center;
                Color(field, Control.ForegroundProperty, SystemColors.WindowTextBrushKey, "TextBrush");
                Color(field, Control.BackgroundProperty, SystemColors.WindowBrushKey, "CanvasBrush");
                Color(field, Control.BorderBrushProperty, SystemColors.WindowTextBrushKey, "BorderBrush");
                Color(field, System.Windows.Controls.Primitives.TextBoxBase.CaretBrushProperty, SystemColors.WindowTextBrushKey, "TextBrush");
            }
            FitSearchField(panel, editor.TextArea.ActualWidth);
            StyleButtons(panel);
        };
        editor.TextArea.SizeChanged += (_, args) => FitSearchField(panel, args.NewSize.Width);
    }

    private static TextBox? SearchField(SearchPanel panel) =>
        panel.Template?.FindName("PART_searchTextBox", panel) as TextBox;

    private static void FitSearchField(SearchPanel panel, double width)
    {
        if (width > 0 && SearchField(panel) is { } field)
            field.Width = Math.Clamp(width - 120, 75, 150);
    }

    private static void Color(FrameworkElement element, DependencyProperty property, ResourceKey highContrast, string theme) =>
        element.SetResourceReference(property, SystemParameters.HighContrast ? highContrast : theme);

    private static void StyleButtons(DependencyObject parent)
    {
        if (parent is Button button)
        {
            var next = button.Command == SearchCommands.FindNext;
            var close = button.Command == SearchCommands.CloseSearchPanel;
            if (next || close || button.Command == SearchCommands.FindPrevious)
            {
                var label = close ? "検索を閉じる" : next ? "次の一致" : "前の一致";
                AutomationProperties.SetName(button, label);
                button.ToolTip = label + (close ? " (Esc)" : next ? " (F3)" : " (Shift+F3)");
                button.MinWidth = button.MinHeight = 0;
                button.Width = close ? 24 : 28;
                button.Height = 26;
                button.Margin = new Thickness(2);
                button.Padding = new Thickness(0);
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                button.VerticalContentAlignment = VerticalAlignment.Center;
                Color(button, Control.ForegroundProperty, SystemColors.ControlTextBrushKey, "TextBrush");
                Color(button, Control.BackgroundProperty, SystemColors.ControlBrushKey, "RaisedBrush");
                Color(button, Control.BorderBrushProperty, SystemColors.ControlTextBrushKey, "BorderBrush");
                var arrow = new Path
                {
                    Data = Geometry.Parse(close ? "M 4,4 L 12,12 M 12,4 L 4,12" :
                        next ? "M 2,8 L 8,14 L 14,8 M 8,2 L 8,14" : "M 2,8 L 8,2 L 14,8 M 8,2 L 8,14"),
                    Width = close ? 11 : 17,
                    Height = close ? 11 : 17,
                    Stretch = Stretch.Uniform,
                    StrokeThickness = 2.2,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    IsHitTestVisible = false
                };
                arrow.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground)) { Source = button });
                button.Content = arrow;
            }
            return;
        }
        if (parent is DropDownButton options)
            Color(options, Control.ForegroundProperty, SystemColors.ControlTextBrushKey, "TextBrush");
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
            StyleButtons(VisualTreeHelper.GetChild(parent, i));
    }
}
