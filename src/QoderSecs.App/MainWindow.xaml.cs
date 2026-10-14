using System.ComponentModel;
using System.Windows;
using QoderSecs.App.ViewModels;

namespace QoderSecs.App;

public partial class MainWindow : Window
{
    private bool _canClose;

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_canClose)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        IsEnabled = false;

        if (DataContext is MainViewModel viewModel)
        {
            await viewModel.FlushAsync();
            viewModel.Dispose();
        }

        _canClose = true;
        _ = Dispatcher.BeginInvoke(Close);
    }
}
