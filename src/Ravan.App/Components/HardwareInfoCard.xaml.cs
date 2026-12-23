using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ravan.App.Components;

public partial class HardwareInfoCard : UserControl
{
    public static readonly DependencyProperty IconDataProperty =
        DependencyProperty.Register(nameof(IconData), typeof(Geometry), typeof(HardwareInfoCard),
            new PropertyMetadata(Geometry.Parse("M 4,4 H 20 V 20 H 4 Z")));

    public static readonly DependencyProperty HeaderTitleProperty =
        DependencyProperty.Register(nameof(HeaderTitle), typeof(string), typeof(HardwareInfoCard), new PropertyMetadata("HARDWARE"));

    public static readonly DependencyProperty PrimarySpecProperty =
        DependencyProperty.Register(nameof(PrimarySpec), typeof(string), typeof(HardwareInfoCard), new PropertyMetadata("--"));

    public static readonly DependencyProperty SecondarySpecProperty =
        DependencyProperty.Register(nameof(SecondarySpec), typeof(string), typeof(HardwareInfoCard), new PropertyMetadata(""));

    public static readonly DependencyProperty AccentBrushProperty =
        DependencyProperty.Register(nameof(AccentBrush), typeof(Brush), typeof(HardwareInfoCard), new PropertyMetadata(Brushes.Cyan));

    public HardwareInfoCard()
    {
        InitializeComponent();
    }

    public Geometry IconData { get => (Geometry)GetValue(IconDataProperty); set => SetValue(IconDataProperty, value); }
    public string HeaderTitle { get => (string)GetValue(HeaderTitleProperty); set => SetValue(HeaderTitleProperty, value); }
    public string PrimarySpec { get => (string)GetValue(PrimarySpecProperty); set => SetValue(PrimarySpecProperty, value); }
    public string SecondarySpec { get => (string)GetValue(SecondarySpecProperty); set => SetValue(SecondarySpecProperty, value); }
    public Brush AccentBrush { get => (Brush)GetValue(AccentBrushProperty); set => SetValue(AccentBrushProperty, value); }
}
