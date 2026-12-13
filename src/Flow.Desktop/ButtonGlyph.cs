using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Flow.Desktop;

internal static class ButtonGlyph
{
    public static Path Arrow(Button button, bool next) =>
        Create(button, next ? "M 2,6 L 6,10 L 10,6 M 6,2 V 10" : "M 2,6 L 6,2 L 10,6 M 6,2 V 10",
            size: 12, thickness: 1.6, Stretch.None);

    public static Path Close(Button button) =>
        Create(button, "M 4,4 L 12,12 M 12,4 L 4,12", size: 11, thickness: 2.2, Stretch.Uniform);

    private static Path Create(Button button, string outline, double size, double thickness, Stretch stretch)
    {
        var path = new Path
        {
            Data = Geometry.Parse(outline),
            Width = size,
            Height = size,
            Stretch = stretch,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground)) { Source = button });
        return path;
    }
}
