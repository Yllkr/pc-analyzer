using System.Windows;
using System.Windows.Media;

namespace PCAnalyzer.Controls;

/// <summary>
/// A lightweight frametime line graph, redrawn whenever new frames arrive. The scale grows to
/// the largest recent spike (at least 33 ms) so stutters stand out against smooth frames.
/// </summary>
public sealed class FrametimeGraph : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(double[]), typeof(FrametimeGraph),
        new FrameworkPropertyMetadata(Array.Empty<double>(), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(FrametimeGraph),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x55, 0xD6, 0xBE)), FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Pen GuidePen = CreateGuidePen();

    public double[] Values
    {
        get => (double[])GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
        double[] values = Values;
        if (values.Length < 2 || width <= 0 || height <= 0)
        {
            return;
        }

        double scale = Math.Max(33.3, values.Max()) * 1.1;
        // Guide line at 16.7 ms (60 FPS).
        double guide = height - 16.7 / scale * height;
        drawingContext.DrawLine(GuidePen, new Point(0, guide), new Point(width, guide));

        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            double step = width / (LiveFrameGraphCapacity - 1);
            double x = width - (values.Length - 1) * step;
            context.BeginFigure(new Point(x, height - values[0] / scale * height), false, false);
            for (int index = 1; index < values.Length; index++)
            {
                x += step;
                context.LineTo(new Point(x, height - values[index] / scale * height), true, false);
            }
        }

        geometry.Freeze();
        var pen = new Pen(Stroke, 1.3);
        pen.Freeze();
        drawingContext.DrawGeometry(null, pen, geometry);
    }

    private const int LiveFrameGraphCapacity = Benchmarking.LiveFrameStats.GraphLength;

    private static Pen CreateGuidePen()
    {
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x50, 0x8B, 0x9A, 0xB3)), 1) { DashStyle = DashStyles.Dash };
        pen.Freeze();
        return pen;
    }
}
