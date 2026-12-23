using System.Windows;
using System.Windows.Media;

namespace Ravan.App.Controls;

/// <summary>
/// Lightweight hardware-accelerated 0..100% time-series chart with optional secondary series.
/// Uses StreamGeometry in OnRender to avoid visual-tree bloat during live 1 Hz telemetry updates.
/// </summary>
public sealed class TelemetryChart : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty =
        DependencyProperty.Register(
            nameof(Values),
            typeof(IReadOnlyList<double>),
            typeof(TelemetryChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SecondaryValuesProperty =
        DependencyProperty.Register(
            nameof(SecondaryValues),
            typeof(IReadOnlyList<double>),
            typeof(TelemetryChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LineBrushProperty =
        DependencyProperty.Register(
            nameof(LineBrush),
            typeof(Brush),
            typeof(TelemetryChart),
            new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    private static Brush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public static readonly DependencyProperty FillBrushProperty =
        DependencyProperty.Register(
            nameof(FillBrush),
            typeof(Brush),
            typeof(TelemetryChart),
            new FrameworkPropertyMetadata(CreateFrozenBrush(45, 30, 144, 255), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SecondaryLineBrushProperty =
        DependencyProperty.Register(
            nameof(SecondaryLineBrush),
            typeof(Brush),
            typeof(TelemetryChart),
            new FrameworkPropertyMetadata(Brushes.MediumPurple, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridLineBrushProperty =
        DependencyProperty.Register(
            nameof(GridLineBrush),
            typeof(Brush),
            typeof(TelemetryChart),
            new FrameworkPropertyMetadata(CreateFrozenBrush(40, 128, 128, 128), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxCapacityPointsProperty =
        DependencyProperty.Register(
            nameof(MaxCapacityPoints),
            typeof(int),
            typeof(TelemetryChart),
            new FrameworkPropertyMetadata(120, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double>? Values
    {
        get => (IReadOnlyList<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public IReadOnlyList<double>? SecondaryValues
    {
        get => (IReadOnlyList<double>?)GetValue(SecondaryValuesProperty);
        set => SetValue(SecondaryValuesProperty, value);
    }

    public Brush LineBrush
    {
        get => (Brush)GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public Brush FillBrush
    {
        get => (Brush)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public Brush SecondaryLineBrush
    {
        get => (Brush)GetValue(SecondaryLineBrushProperty);
        set => SetValue(SecondaryLineBrushProperty, value);
    }

    public Brush GridLineBrush
    {
        get => (Brush)GetValue(GridLineBrushProperty);
        set => SetValue(GridLineBrushProperty, value);
    }

    public int MaxCapacityPoints
    {
        get => (int)GetValue(MaxCapacityPointsProperty);
        set => SetValue(MaxCapacityPointsProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 4 || height < 4)
        {
            return;
        }

        // Draw horizontal reference grid lines at 25%, 50%, 75%
        var gridPen = new Pen(GridLineBrush, 1.0);
        gridPen.Freeze();

        for (var i = 1; i <= 3; i++)
        {
            var y = height * (i / 4.0);
            dc.DrawLine(gridPen, new Point(0, y), new Point(width, y));
        }

        DrawSeries(dc, Values, LineBrush, FillBrush, width, height, fillArea: true, thickness: 2.0, dashed: false);
        DrawSeries(dc, SecondaryValues, SecondaryLineBrush, null, width, height, fillArea: false, thickness: 1.6, dashed: true);
    }

    private void DrawSeries(
        DrawingContext dc,
        IReadOnlyList<double>? points,
        Brush strokeBrush,
        Brush? fillBrush,
        double width,
        double height,
        bool fillArea,
        double thickness,
        bool dashed)
    {
        if (points is null || points.Count == 0)
        {
            return;
        }

        var capacity = Math.Max(10, MaxCapacityPoints);
        var stepX = width / Math.Max(1, capacity - 1);
        var startSlot = Math.Max(0, capacity - points.Count);

        Point PointAt(int index)
        {
            var val = Math.Clamp(points[index], 0.0, 100.0);
            var x = (startSlot + index) * stepX;
            var y = height - (val / 100.0) * (height - 4) - 2;
            return new Point(x, y);
        }

        if (points.Count == 1)
        {
            var p = PointAt(0);
            dc.DrawEllipse(strokeBrush, null, p, 2.5, 2.5);
            return;
        }

        if (fillArea && fillBrush is not null)
        {
            var fillGeo = new StreamGeometry();
            using (var ctx = fillGeo.Open())
            {
                var first = PointAt(0);
                var last = PointAt(points.Count - 1);
                ctx.BeginFigure(new Point(first.X, height), isFilled: true, isClosed: true);
                ctx.LineTo(first, isStroked: false, isSmoothJoin: false);
                for (var i = 1; i < points.Count; i++)
                {
                    ctx.LineTo(PointAt(i), isStroked: false, isSmoothJoin: false);
                }
                ctx.LineTo(new Point(last.X, height), isStroked: false, isSmoothJoin: false);
            }
            fillGeo.Freeze();
            dc.DrawGeometry(fillBrush, null, fillGeo);
        }

        var lineGeo = new StreamGeometry();
        using (var ctx = lineGeo.Open())
        {
            ctx.BeginFigure(PointAt(0), isFilled: false, isClosed: false);
            for (var i = 1; i < points.Count; i++)
            {
                ctx.LineTo(PointAt(i), isStroked: true, isSmoothJoin: true);
            }
        }
        lineGeo.Freeze();

        var pen = new Pen(strokeBrush, thickness);
        if (dashed)
        {
            pen.DashStyle = new DashStyle(new[] { 4.0, 3.0 }, 0);
        }
        pen.Freeze();
        dc.DrawGeometry(null, pen, lineGeo);
    }
}
