using System.Windows;
using System.Windows.Controls;

namespace Ravan.App.Components;

public partial class ErrorState : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(ErrorState), new PropertyMetadata("Unavailable"));

    public static readonly DependencyProperty MessageProperty =
        DependencyProperty.Register(nameof(MessageProperty), typeof(string), typeof(ErrorState), new PropertyMetadata(""));

    public ErrorState()
    {
        InitializeComponent();
    }

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Message { get => (string)GetValue(MessageProperty); set => SetValue(MessageProperty, value); }
}
