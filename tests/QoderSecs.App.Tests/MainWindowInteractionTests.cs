using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using QoderSecs.App.Commands;
using QoderSecs.App.ViewModels;
using QoderSecs.Core.Connection;
using QoderSecs.Core.Messages;

namespace QoderSecs.App.Tests;

[TestClass]
public sealed class MainWindowInteractionTests
{
    [TestMethod]
    public void RecordFilterKeys_EnterAppliesAndEscapeClears()
    {
        WpfTestSupport.RunOnSta(() =>
        {
            using var owner = WpfTestSupport.CreateOwner();
            var matching = WpfTestSupport.Record();
            owner.Records.Add(matching);
            owner.Records.Add(WpfTestSupport.Record(2, 41));
            var window = WpfTestSupport.CreateWindow(owner);
            owner.RecordFilterText = "S6F11";

            var enter = WpfTestSupport.Key(Key.Enter);
            WpfTestSupport.Invoke(window, "RecordFilterKeyDown", window.RecordFilterBox, enter);

            Assert.IsTrue(enter.Handled);
            Assert.IsTrue(owner.IsRecordFilterActive);
            Assert.AreEqual(matching, owner.RecordsView.Cast<CommunicationRecord>().Single());

            var escape = WpfTestSupport.Key(Key.Escape);
            WpfTestSupport.Invoke(window, "RecordFilterKeyDown", window.RecordFilterBox, escape);
            Assert.IsTrue(escape.Handled);
            Assert.IsFalse(owner.IsRecordFilterActive);
            Assert.AreEqual(2, owner.RecordsView.Cast<CommunicationRecord>().Count());
        });
    }

    [TestMethod]
    public void TextDragAndDrop_KeepsSmallEditorBehaviorAndReplacesLargeValue()
    {
        WpfTestSupport.RunOnSta(() =>
        {
            using var owner = WpfTestSupport.CreateOwner();
            owner.SelectedMessage = WpfTestSupport.Entry();
            var window = WpfTestSupport.CreateWindow(owner);
            var node = owner.StructureRootItems.Single();
            var editor = new TextBox { DataContext = node };
            var smallData = new DataObject(DataFormats.UnicodeText, "small");

            var over = WpfTestSupport.Drag(smallData, editor);
            WpfTestSupport.Invoke(window, "ValueBoxPreviewDragOver", editor, over);
            Assert.AreEqual(DragDropEffects.Copy, over.Effects);
            Assert.IsFalse(over.Handled, "TextBox 的默认插入行为不能被吞掉");

            var smallDrop = WpfTestSupport.Drag(smallData, editor);
            smallDrop.RoutedEvent = DragDrop.DropEvent;
            WpfTestSupport.Invoke(window, "ValueBoxPreviewDrop", editor, smallDrop);
            Assert.IsFalse(smallDrop.Handled);
            Assert.AreEqual("x", node.Node.ValueText);

            var large = new string('x', StructureNode.LargeValueCharacterThreshold + 1);
            var largeDrop = WpfTestSupport.Drag(new DataObject(DataFormats.UnicodeText, large), editor);
            largeDrop.RoutedEvent = DragDrop.DropEvent;
            WpfTestSupport.Invoke(window, "ValueBoxPreviewDrop", editor, largeDrop);
            Assert.IsTrue(largeDrop.Handled);
            Assert.AreEqual(large.Length, node.Node.ValueText.Length);
            Assert.IsTrue(node.Node.IsLargeValue);
            StringAssert.Contains(owner.StatusMessage, "已整段替换");
        });
    }

    [TestMethod]
    public void FileDragOver_UsesLibraryExtensionAndPopupPlacementStaysAligned()
    {
        WpfTestSupport.RunOnSta(() =>
        {
            using var owner = WpfTestSupport.CreateOwner();
            var window = WpfTestSupport.CreateWindow(owner);
            var library = new DataObject(DataFormats.FileDrop, new[] { "library.sxml", "ignored.xml" });
            var accepted = WpfTestSupport.Drag(library, window.MessageList);
            WpfTestSupport.Invoke(window, "MessageAreaDragOver", window.MessageList, accepted);
            Assert.AreEqual(DragDropEffects.Copy, accepted.Effects);
            Assert.IsTrue(accepted.Handled);

            var rejected = WpfTestSupport.Drag(
                new DataObject(DataFormats.FileDrop, new[] { "notes.txt" }),
                window.MessageList);
            WpfTestSupport.Invoke(window, "MessageAreaDragOver", window.MessageList, rejected);
            Assert.AreEqual(DragDropEffects.None, rejected.Effects);

            var placements = WpfTestSupport.InvokeStatic<CustomPopupPlacement[]>(
                typeof(MainWindow),
                "PlaceConfigPanel",
                new Size(500, 400),
                new Size(120, 32),
                new Point(0, 0));
            Assert.HasCount(2, placements);
            Assert.AreEqual(-370.0, placements[0].Point.X);
            Assert.AreEqual(36.0, placements[0].Point.Y);
            Assert.AreEqual(-10.0, placements[1].Point.X);
        });
    }

    [TestMethod]
    public void RightClickAndEscape_SelectRowAndCloseConfigPanel()
    {
        WpfTestSupport.RunOnSta(() =>
        {
            using var owner = WpfTestSupport.CreateOwner();
            var window = WpfTestSupport.CreateWindow(owner);
            var row = new TreeViewItem();
            var rightClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            };
            WpfTestSupport.Invoke(window, "NodeItemPreviewMouseRightButtonDown", row, rightClick);
            Assert.IsTrue(row.IsSelected);
            Assert.IsFalse(rightClick.Handled);

            owner.IsConfigPanelOpen = true;
            var escape = WpfTestSupport.Key(Key.Escape);
            WpfTestSupport.Invoke(window, "WindowPreviewKeyDown", window, escape);
            Assert.IsTrue(escape.Handled);
            Assert.IsFalse(owner.IsConfigPanelOpen);
        });
    }

    [TestMethod]
    public void TypePickerNavigation_ActivatesExpectedOptionAndCloses()
    {
        WpfTestSupport.RunOnSta(() =>
        {
            var selected = new List<SecsItemType>();
            var picker = new TypePicker
            {
                ItemsSource = ItemTypeOption.All,
                Command = new RelayCommand<SecsItemType>(selected.Add)
            };
            Assert.HasCount(15, picker.TypePanel.Children);

            var open = WpfTestSupport.Key(Key.Enter);
            WpfTestSupport.Invoke(picker, "RootPreviewKeyDown", picker, open);
            Assert.IsTrue(open.Handled, "Enter 必须接管键盘打开请求");

            WpfTestSupport.Invoke(picker, "SetActive", -1);
            WpfTestSupport.Invoke(picker, "MoveActive", Key.Down);
            WpfTestSupport.Invoke(picker, "MoveActive", Key.Right);
            WpfTestSupport.Invoke(picker, "MoveActive", Key.Down);
            Assert.IsTrue(TypePicker.GetIsActive(picker.TypePanel.Children[6]));

            WpfTestSupport.Invoke(picker, "Activate", ItemTypeOption.All[6]);
            Assert.IsFalse(picker.TypeDrop.IsOpen);
            Assert.AreEqual(ItemTypeOption.All[6].Type, selected.Single());

            WpfTestSupport.Invoke(picker, "CloseAndReturnFocus");
            Assert.IsFalse(picker.TypeDrop.IsOpen);
            Assert.HasCount(1, selected);
        });
    }
}
