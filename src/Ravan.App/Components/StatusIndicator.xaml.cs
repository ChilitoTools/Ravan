using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ravan.App.Components;

public partial class StatusIndicator : UserControl
{
    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(nameof(Label), typeof(string), typeof(StatusIndicator), new PropertyMetadata("Operational"));

    public static readonly DependencyProperty IndicatorBrushProperty =
        DependencyProperty.Register(nameof(IndicatorBrush), typeof(Brush), typeof(StatusIndicator), new PropertyMetadata(Brushes.MediumSpringGreen));

    public StatusIndicator()
    {
        InitializeComponent();
    }

    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public Brush IndicatorBrush { get => (Brush)GetValue(IndicatorBrushProperty); set => SetValue(IndicatorBrushProperty, value); }
}
