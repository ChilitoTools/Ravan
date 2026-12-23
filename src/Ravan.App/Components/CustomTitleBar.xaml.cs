using System.Windows;
using System.Windows.Controls;

namespace Ravan.App.Components;

public partial class CustomTitleBar : UserControl
{
    public CustomTitleBar()
    {
        InitializeComponent();
    }

    private void OnTrayClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow win)
        {
            win.HideToTray();
        }
    }

    private void OnMinClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is Window win)
        {
            win.WindowState = WindowState.Minimized;
        }
    }

    private void OnMaxClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is Window win)
        {
            win.WindowState = win.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow win)
        {
            win.RequestExplicitClose();
        }
    }
}
