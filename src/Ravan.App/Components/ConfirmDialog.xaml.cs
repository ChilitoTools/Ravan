using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using Ravan.App.ViewModels;

namespace Ravan.App.Components;

public partial class ConfirmDialog : UserControl
{
    public ConfirmDialog()
    {
        InitializeComponent();
    }

    private void OnDialogVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true)
        {
            return;
        }

        if (DataContext is MainViewModel { ReducedMotionEnabled: true })
        {
            DialogCard.Opacity = 1.0;
            return;
        }

        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(210))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        DialogCard.BeginAnimation(OpacityProperty, fade);
    }
}
