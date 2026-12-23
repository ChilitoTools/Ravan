using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ravan.App.ViewModels;

namespace Ravan.App.Components;

public partial class CommandPalette : UserControl
{
    public CommandPalette()
    {
        InitializeComponent();
    }

    private void OnPaletteVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            Dispatcher.BeginInvoke(() => QueryBox.Focus());
        }
    }

    private void OnBackdropClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.CloseCommandPaletteCommand.Execute(null);
        }
    }

    private void OnModalInnerClick(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is MainViewModel vmEsc)
        {
            vmEsc.CloseCommandPaletteCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && DataContext is MainViewModel vmEnter)
        {
            vmEnter.ExecuteSelectedPaletteCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Down && ResultsList.Items.Count > 0)
        {
            var next = Math.Min(ResultsList.Items.Count - 1, ResultsList.SelectedIndex + 1);
            ResultsList.SelectedIndex = next;
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && ResultsList.Items.Count > 0)
        {
            var prev = Math.Max(0, ResultsList.SelectedIndex - 1);
            ResultsList.SelectedIndex = prev;
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            e.Handled = true;
        }
    }

    private void OnResultsKeyDown(object sender, KeyEventArgs e) => OnQueryKeyDown(sender, e);

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.ExecuteSelectedPaletteCommand.Execute(null);
        }
    }
}
