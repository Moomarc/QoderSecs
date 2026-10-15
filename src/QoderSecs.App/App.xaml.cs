using System.IO;
using System.Windows;
using System.Windows.Threading;
using QoderSecs.App.ViewModels;
using QoderSecs.Core.Profiles;

namespace QoderSecs.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try
        {
            var paths = new AppDataPaths(AppContext.BaseDirectory);
            paths.EnsureCreated();
            var viewModel = new MainViewModel(new ConnectionSettingsStore(paths.SettingsPath));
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

    /// <summary>进程一崩，没保存的消息库就一起没了，所以最后兜一层。</summary>
    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"出现未处理的异常，这一步操作已中止：{e.Exception.Message}",
            "QoderSecs",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
