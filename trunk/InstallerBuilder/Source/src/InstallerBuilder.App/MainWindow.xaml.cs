using System.Windows;
using InstallerBuilder.App.ViewModels;
using InstallerBuilder.App.Services;
namespace InstallerBuilder.App;
public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        var viewModel = new MainViewModel(new ProjectDialogs(this),
            engine: new SetupInstallerBuildEngine(),
            recentStore: new RecentProjectsService(RecentProjectsService.DefaultPath));
        DataContext = viewModel;
        Closing += (_, args) => args.Cancel = !viewModel.ConfirmDiscardChanges();
    }
}
