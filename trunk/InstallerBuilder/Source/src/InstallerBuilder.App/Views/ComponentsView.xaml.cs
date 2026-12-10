using System.Windows;
using System.Windows.Controls;
using InstallerBuilder.App.ViewModels;

namespace InstallerBuilder.App.Views;

public partial class ComponentsView : UserControl
{
    public ComponentsView() => InitializeComponent();
    private async void ViewVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && DataContext is ComponentsViewModel model) await model.EnsureTreeAsync();
    }
    private async void ViewDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && e.NewValue is ComponentsViewModel model) await model.EnsureTreeAsync();
    }
    private async void NodeExpanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: SourceNodeViewModel node }) await node.LoadAsync();
        e.Handled = true;
    }
    private void SourceSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is ComponentsViewModel model) model.SelectedNode = e.NewValue as SourceNodeViewModel;
    }
}
