using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using QoderSecs.App.ViewModels;
using QoderSecs.Core.Messages;

namespace QoderSecs.App.Tests;

[TestClass]
public sealed class MainWindowVisualTests
{
    [TestMethod]
    public void DefaultSize_ResourcesLayoutAndRender_AreValid() =>
        Verify(1360, 860, "mainwindow-1360x860.png");

    [TestMethod]
    public void MinimumSize_ResourcesLayoutAndRender_AreValid() =>
        Verify(1040, 680, "mainwindow-1040x680.png");

    private static void Verify(int width, int height, string snapshotName)
    {
        WpfTestSupport.RunOnSta(() =>
        {
            using var owner = WpfTestSupport.CreateOwner();
            owner.NewMessageCommand.Execute(null);
            owner.StreamText = "6";
            owner.FunctionText = "11";
            owner.MessageDescription = "Visual test";
            owner.AddChildCommand.Execute(SecsItemType.A);
            var selectedNode = owner.StructureRootItems.Single();
            selectedNode.EditValue = "x";
            selectedNode.IsSelected = true;
            var record = WpfTestSupport.Record();
            owner.Records.Add(record);
            owner.SelectedRecord = record;
            var window = WpfTestSupport.CreateWindow(owner);

            var root = WpfTestSupport.Layout(window, width, height);

            Assert.AreEqual(1040.0, window.MinWidth);
            Assert.AreEqual(680.0, window.MinHeight);
            Assert.IsTrue(window.UseLayoutRounding);
            Assert.AreEqual(TextFormattingMode.Ideal, TextOptions.GetTextFormattingMode(window));
            AssertBrush(window, "WindowBackgroundBrush", "#F3F5F8");
            AssertBrush(window, "PrimaryBrush", "#4656A6");
            AssertBrush(window, "DangerBrush", "#C93C37");
            StringAssert.Contains(window.FindResource("UiFontFamily").ToString(), "Sarasa UI SC");
            StringAssert.Contains(window.FindResource("MonoFontFamily").ToString(), "Cascadia Mono");

            Assert.AreEqual(1, window.MessageList.Items.Count);
            Assert.AreEqual(1, window.StructureTree.Items.Count);
            Assert.AreEqual(1, window.RecordList.Items.Count);
            Assert.IsGreaterThanOrEqualTo(96.0, window.MessageColumn.Width);
            Assert.IsTrue(window.ConnectButton.IsEnabled);
            Assert.IsFalse(window.SendButton.IsEnabled);
            StringAssert.Contains(window.RecordDetailBox.Text, "S6F11");
            AssertBindingValid(window.MessageList, ItemsControl.ItemsSourceProperty);
            AssertBindingValid(window.StructureTree, ItemsControl.ItemsSourceProperty);
            AssertBindingValid(window.RecordList, ItemsControl.ItemsSourceProperty);
            AssertBindingValid(window.RecordDetailBox, TextBox.TextProperty);
            AssertBindingValid(window.RecordFilterBox, TextBox.TextProperty);
            AssertBindingValid(window.MessageAutoReplyCombo, ItemsControl.ItemsSourceProperty);
            WpfTestSupport.AssertWithin(root, window.MessageList);
            WpfTestSupport.AssertWithin(root, window.StructureTree);
            WpfTestSupport.AssertWithin(root, window.SendButton);
            WpfTestSupport.AssertWithin(root, window.PropertyBar);
            WpfTestSupport.AssertWithin(root, window.RecordList);
            WpfTestSupport.AssertWithin(root, window.RecordDetailBox);

            var bitmap = WpfTestSupport.Render(root, width, height, snapshotName);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            Assert.IsTrue(pixels.Any(value => value != 0), "离屏渲染结果完全透明");
        });
    }

    private static void AssertBindingValid(DependencyObject target, DependencyProperty property)
    {
        var expression = BindingOperations.GetBindingExpression(target, property);
        Assert.IsNotNull(expression, $"{property.Name} 缺少绑定");
        Assert.IsFalse(expression.HasError, $"{property.Name} 绑定失败：{expression.ValidationError}");
    }

    private static void AssertBrush(FrameworkElement element, string resourceKey, string expectedHex)
    {
        var brush = element.FindResource(resourceKey) as SolidColorBrush;
        Assert.IsNotNull(brush, $"缺少画刷资源 {resourceKey}");
        var expected = (Color)ColorConverter.ConvertFromString(expectedHex);
        Assert.AreEqual(expected, brush.Color, resourceKey);
    }
}
