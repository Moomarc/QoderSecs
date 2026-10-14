using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using QoderSecs.App.ViewModels;

namespace QoderSecs.App;

public partial class MainWindow : Window
{
    private bool _canClose;

    public MainWindow()
    {
        InitializeComponent();

        // Insert 键开菜单时临时改成贴着节点弹；关掉后恢复跟鼠标，
        // 否则右键菜单会跑到节点下面去，不像右键菜单。
        if (FindResource("NodeContextMenu") is ContextMenu nodeMenu)
        {
            nodeMenu.Closed += (_, _) =>
                nodeMenu.Placement = PlacementMode.MousePoint;
        }
    }

    /// <summary>WPF 的 TreeViewItem 右键不会自动选中，不补这一步右键菜单就会作用在旧选中项上。</summary>
    private void SelectNodeOnRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is TreeViewItem item)
        {
            item.IsSelected = true;
        }
    }

    /// <summary>
    /// 树的快捷键：Delete 直接删选中节点；Insert 打开选中节点的右键菜单，
    /// 键盘用户从那里进「添加子项 / 添加同级」的类型二级菜单。
    /// </summary>
    private void StructureTreePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        if (e.Key == Key.Delete)
        {
            viewModel.DeleteNodeCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Insert || sender is not TreeView tree)
        {
            return;
        }

        var item = tree.ItemContainerGenerator.ContainerFromItem(tree.SelectedItem) as TreeViewItem;
        if (item?.ContextMenu is { } menu)
        {
            // 菜单是资源里的共享实例，不先指定 PlacementTarget 它既不知道弹在哪，
            // 也拿不到节点的数据上下文，菜单项的绑定全是空的。
            // 右键打开时 WPF 自己按鼠标定位；键盘打开默认也落在鼠标处，得改成贴着节点。
            menu.PlacementTarget = item;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
            e.Handled = true;
        }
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
