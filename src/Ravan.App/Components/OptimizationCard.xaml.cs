using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ravan.App.Components;

public partial class OptimizationCard : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(OptimizationCard), new PropertyMetadata("Optimization"));

    public static readonly DependencyProperty BadgeTextProperty =
        DependencyProperty.Register(nameof(BadgeText), typeof(string), typeof(OptimizationCard), new PropertyMetadata("REVERSIBLE"));

    public static readonly DependencyProperty DescriptionProperty =
        DependencyProperty.Register(nameof(Description), typeof(string), typeof(OptimizationCard), new PropertyMetadata(""));

    public static readonly DependencyProperty PrimaryActionLabelProperty =
        DependencyProperty.Register(nameof(PrimaryActionLabel), typeof(string), typeof(OptimizationCard), new PropertyMetadata("Apply"));

    public static readonly DependencyProperty RollbackActionLabelProperty =
        DependencyProperty.Register(nameof(RollbackActionLabel), typeof(string), typeof(OptimizationCard), new PropertyMetadata("Restore"));

    public static readonly DependencyProperty PrimaryCommandProperty =
        DependencyProperty.Register(nameof(PrimaryCommand), typeof(ICommand), typeof(OptimizationCard), new PropertyMetadata(null));

    public static readonly DependencyProperty RollbackCommandProperty =
        DependencyProperty.Register(nameof(RollbackCommand), typeof(ICommand), typeof(OptimizationCard), new PropertyMetadata(null));

    public static readonly DependencyProperty HasRollbackProperty =
        DependencyProperty.Register(nameof(HasRollback), typeof(bool), typeof(OptimizationCard), new PropertyMetadata(true));

    public OptimizationCard()
    {
        InitializeComponent();
    }

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string BadgeText { get => (string)GetValue(BadgeTextProperty); set => SetValue(BadgeTextProperty, value); }
    public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
    public string PrimaryActionLabel { get => (string)GetValue(PrimaryActionLabelProperty); set => SetValue(PrimaryActionLabelProperty, value); }
    public string RollbackActionLabel { get => (string)GetValue(RollbackActionLabelProperty); set => SetValue(RollbackActionLabelProperty, value); }
    public ICommand? PrimaryCommand { get => (ICommand?)GetValue(PrimaryCommandProperty); set => SetValue(PrimaryCommandProperty, value); }
    public ICommand? RollbackCommand { get => (ICommand?)GetValue(RollbackCommandProperty); set => SetValue(RollbackCommandProperty, value); }
    public bool HasRollback { get => (bool)GetValue(HasRollbackProperty); set => SetValue(HasRollbackProperty, value); }
}
