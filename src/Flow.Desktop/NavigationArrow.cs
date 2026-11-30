using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Flow.Desktop;

internal static class NavigationArrow
{
    public static Path Create(Button button, bool next)
    {
        var path = new Path
        {
            Data = Geometry.Parse(next ? "M 2,6 L 6,10 L 10,6 M 6,2 V 10" : "M 2,6 L 6,2 L 10,6 M 6,2 V 10"),
            Width = 12,
            Height = 12,
            Stretch = Stretch.None,
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground)) { Source = button });
        return path;
    }
}
