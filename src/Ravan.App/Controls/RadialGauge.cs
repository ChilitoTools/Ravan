using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Ravan.App.Controls;

/// <summary>
/// Hardware-accelerated circular ring gauge for live CPU, RAM, and Commit telemetry.
/// Locks FlowDirection to LeftToRight so numbers and % symbols never mirror inside RTL layouts.
/// </summary>
public sealed class RadialGauge : FrameworkElement
{
    static RadialGauge()
    {
        FlowDirectionProperty.OverrideMetadata(
            typeof(RadialGauge),
            new FrameworkPropertyMetadata(FlowDirection.LeftToRight));
    }

    public RadialGauge()
    {
        FlowDirection = FlowDirection.LeftToRight;
    }

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(
            nameof(Value),
            typeof(double),
            typeof(RadialGauge),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CenterTitleProperty =
        DependencyProperty.Register(
            nameof(CenterTitle),
            typeof(string),
            typeof(RadialGauge),
            new FrameworkPropertyMetadata("0%", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CenterSubtitleProperty =
        DependencyProperty.Register(
            nameof(CenterSubtitle),
            typeof(string),
            typeof(RadialGauge),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RingBrushProperty =
        DependencyProperty.Register(
            nameof(RingBrush),
            typeof(Brush),
            typeof(RadialGauge),
            new FrameworkPropertyMetadata(Brushes.DeepSkyBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty =
        DependencyProperty.Register(
            nameof(TrackBrush),
            typeof(Brush),
            typeof(RadialGauge),
            new FrameworkPropertyMetadata(CreateFrozenTrackBrush(), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextBrushProperty =
        DependencyProperty.Register(
            nameof(TextBrush),
            typeof(Brush),
            typeof(RadialGauge),
            new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SubTextBrushProperty =
        DependencyProperty.Register(
            nameof(SubTextBrush),
            typeof(Brush),
            typeof(RadialGauge),
            new FrameworkPropertyMetadata(Brushes.LightSlateGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThicknessProperty =
        DependencyProperty.Register(
            nameof(Thickness),
            typeof(double),
            typeof(RadialGauge),
            new FrameworkPropertyMetadata(9.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static Brush CreateFrozenTrackBrush()
    {
        var b = new SolidColorBrush(Color.FromArgb(45, 148, 163, 184));
        b.Freeze();
        return b;
    }

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string CenterTitle { get => (string)GetValue(CenterTitleProperty); set => SetValue(CenterTitleProperty, value); }
    public string CenterSubtitle { get => (string)GetValue(CenterSubtitleProperty); set => SetValue(CenterSubtitleProperty, value); }
    public Brush RingBrush { get => (Brush)GetValue(RingBrushProperty); set => SetValue(RingBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush SubTextBrush { get => (Brush)GetValue(SubTextBrushProperty); set => SetValue(SubTextBrushProperty, value); }
    public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var size = Math.Min(ActualWidth, ActualHeight);
        if (size < 20)
        {
            return;
        }

        var cx = ActualWidth / 2.0;
        var cy = ActualHeight / 2.0;
        var stroke = Math.Max(4.0, Thickness);
        var radius = (size - stroke) / 2.0 - 2.0;
        if (radius <= 4)
        {
            return;
        }

        var trackPen = new Pen(TrackBrush, stroke);
        trackPen.Freeze();
        dc.DrawEllipse(null, trackPen, new Point(cx, cy), radius, radius);

        // Subtle inner precision dial ring
        if (radius > 16)
        {
            var innerPen = new Pen(TrackBrush, 1.0);
            innerPen.Freeze();
            dc.DrawEllipse(null, innerPen, new Point(cx, cy), radius - stroke * 0.72, radius - stroke * 0.72);
        }

        var clamped = Math.Clamp(Value, 0.0, 100.0);
        if (clamped > 0.4)
        {
            var angleDeg = (clamped / 100.0) * 359.4;
            var startRad = -Math.PI / 2.0;
            var endRad = startRad + (angleDeg * Math.PI / 180.0);

            var startPt = new Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
            var endPt = new Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));
            var isLargeArc = angleDeg > 180.0;

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(startPt, isFilled: false, isClosed: false);
                ctx.ArcTo(endPt, new Size(radius, radius), 0, isLargeArc, SweepDirection.Clockwise, true, false);
            }
            geo.Freeze();

            var ringPen = new Pen(RingBrush, stroke)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            ringPen.Freeze();
            dc.DrawGeometry(null, ringPen, geo);
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var uiFont = TryFindResource("UiFontFamily") as FontFamily ?? new FontFamily("Segoe UI");
        var typefaceBold = new Typeface(uiFont, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        var typefaceMed = new Typeface(uiFont, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);

        var maxTextWidth = radius * 1.5;
        var fontSize = Math.Max(11, size * 0.21);
        var rawTitle = CenterTitle ?? "";
        var titleText = new FormattedText(rawTitle, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typefaceBold, fontSize, TextBrush, dpi);
        while (titleText.Width > maxTextWidth && fontSize > 9.5)
        {
            fontSize -= 1.0;
            titleText = new FormattedText(rawTitle, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typefaceBold, fontSize, TextBrush, dpi);
        }

        var subText = !string.IsNullOrWhiteSpace(CenterSubtitle)
            ? new FormattedText(CenterSubtitle, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typefaceMed, Math.Max(9.0, size * 0.105), SubTextBrush, dpi)
            : null;

        if (subText is null)
        {
            dc.DrawText(titleText, new Point(cx - titleText.Width / 2.0, cy - titleText.Height / 2.0));
        }
        else
        {
            var totalH = titleText.Height + subText.Height - 2;
            var topY = cy - totalH / 2.0;
            dc.DrawText(titleText, new Point(cx - titleText.Width / 2.0, topY));
            dc.DrawText(subText, new Point(cx - subText.Width / 2.0, topY + titleText.Height - 2));
        }
    }
}
