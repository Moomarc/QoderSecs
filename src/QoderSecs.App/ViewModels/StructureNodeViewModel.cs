using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Xml.Linq;
using QoderSecs.Core.Messages;

namespace QoderSecs.App.ViewModels;

/// <summary>右键菜单和工具栏「＋子项 / ＋同级」共用的类型选项表，顺序即菜单顺序。</summary>
public sealed record ItemTypeOption(SecsItemType Type, string Header)
{
    public static IReadOnlyList<ItemTypeOption> All { get; } =
    [
        new(SecsItemType.List, "L 列表"),
        new(SecsItemType.A, "A 文本"),
        new(SecsItemType.B, "B 二进制"),
        new(SecsItemType.Boolean, "Boolean 布尔"),
        new(SecsItemType.J, "J JIS 文本"),
        new(SecsItemType.I1, "I1 有符号整数"),
        new(SecsItemType.I2, "I2 有符号整数"),
        new(SecsItemType.I4, "I4 有符号整数"),
        new(SecsItemType.I8, "I8 有符号整数"),
        new(SecsItemType.U1, "U1 无符号整数"),
        new(SecsItemType.U2, "U2 无符号整数"),
        new(SecsItemType.U4, "U4 无符号整数"),
        new(SecsItemType.U8, "U8 无符号整数"),
        new(SecsItemType.F4, "F4 浮点"),
        new(SecsItemType.F8, "F8 浮点")
    ];
}

/// <summary>
/// 结构树的一行。包的是 StructureNode 的快照，树每次改动后整体重建，
/// 所以这里不需要监听 XElement 的变化——重建比增量同步简单也不会漏。
/// </summary>
public sealed class StructureNodeViewModel : ObservableObject
{
    private static readonly SolidColorBrush ListBrush = FrozenBrush(0x64, 0x74, 0x8B);
    private static readonly SolidColorBrush TextBrush = FrozenBrush(0x16, 0xA3, 0x4A);
    private static readonly SolidColorBrush BinaryBrush = FrozenBrush(0xD9, 0x77, 0x06);
    private static readonly SolidColorBrush BooleanBrush = FrozenBrush(0x93, 0x33, 0xEA);
    private static readonly SolidColorBrush UnknownBrush = FrozenBrush(0x9C, 0xA3, 0xAF);
    private static readonly SolidColorBrush NumericBrush = FrozenBrush(0x25, 0x63, 0xEB);

    private bool _isExpanded = true;
    private bool _isSelected;

    public StructureNodeViewModel(StructureNode node, StructureNodeViewModel? parent, MainViewModel owner)
    {
        Node = node;
        Element = node.Element;
        Parent = parent;
        Owner = owner;
        owner.RegisterStructureNode(this);

        foreach (var child in node.Children)
        {
            Children.Add(new StructureNodeViewModel(child, this, owner));
        }
    }

    public StructureNode Node { get; }

    public XElement Element { get; }

    public StructureNodeViewModel? Parent { get; }

    public MainViewModel Owner { get; }

    public ObservableCollection<StructureNodeViewModel> Children { get; } = [];

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    /// <summary>
    /// TreeViewItem.IsSelected 双向绑到这里。选中变化要汇到 Owner.SelectedNode 一处，
    /// 否则右键菜单、快捷键和删除各自读到的"选中节点"会对不上。
    /// </summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value) && value)
            {
                Owner.SelectedNode = this;
            }
        }
    }

    /// <summary>色块上的字。未知类型原样显示元素名，让"v1 不编辑"的东西也看得见是什么。</summary>
    public string TypeLabel => Node.ElementName;

    public SolidColorBrush BadgeBrush => Node.ItemType switch
    {
        SecsItemType.List => ListBrush,
        SecsItemType.A or SecsItemType.J => TextBrush,
        SecsItemType.B => BinaryBrush,
        SecsItemType.Boolean => BooleanBrush,
        null => UnknownBrush,
        _ => NumericBrush
    };

    public string DisplayName => Node.Name ?? string.Empty;

    public string ValuePreview => Node.ItemType switch
    {
        SecsItemType.List or null => string.Empty,
        _ when Node.IsArray => $"{Node.Values.Count} 个值 · 数组不可编辑",
        _ => OneLine(Node.SingleValue)
    };

    public bool IsInvalid => Node.ValidationError is not null;

    public string? ValidationError => Node.ValidationError;

    /// <summary>
    /// 树行的自动化名称。不给的话 UIA 拿到的名字是 VM 的 ToString，
    /// 界面走查和读屏软件都读不出这一行是什么。
    /// </summary>
    public string AutomationName =>
        string.Join(' ', new[] { TypeLabel, DisplayName, ValuePreview }.Where(part => part.Length > 0));

    private static string OneLine(string value)
    {
        var flat = value.Replace('\r', ' ').Replace('\n', ' ');
        return flat.Length <= 40 ? flat : $"{flat[..40]}…";
    }

    private static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
