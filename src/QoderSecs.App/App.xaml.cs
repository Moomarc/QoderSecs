using System.IO;
using System.Windows;
using QoderSecs.App.ViewModels;
using QoderSecs.Core.Profiles;

namespace QoderSecs.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            var paths = new AppDataPaths(AppContext.BaseDirectory);
            paths.EnsureCreated();
            var viewModel = new MainViewModel(new ProfileStore(paths.ProfilesDirectory));
            await viewModel.InitializeAsync();

            var window = new MainWindow
            {
                DataContext = viewModel
            };
            MainWindow = window;
            window.Show();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(
                $"初始化失败：{exception.Message}",
                "QoderSecs",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
