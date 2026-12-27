using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;
using QoderSecs.Core.Messages;
using QoderSecs.Core.Localization;

namespace QoderSecs.App.ViewModels;

/// <summary>
/// 右键菜单和工具栏「+子项 / +同级」共用的类型选项表，顺序即菜单顺序：
/// 15 个代号固定 5 列排 3 行，组别靠色块区分。
/// 只给元素代号（L / A / U4 …）：SECS-II 工程师看代号就够，带上中文会让
/// 15 格排不开；Boolean 缩成 BOOL，和其余两字符代号对齐。
/// </summary>
public sealed record ItemTypeOption(SecsItemType Type, string Header)
{
    /// <summary>和结构树的类型色块同一份颜色，两处对同一类型不会认成两种颜色。</summary>
    private TypeTone Tone => TypePalette.Of(Type);

    public SolidColorBrush Background => Tone.Background;

    public SolidColorBrush Border => Tone.Border;

    public SolidColorBrush Foreground => Tone.Foreground;

    public static IReadOnlyList<ItemTypeOption> All { get; } =
    [
        new(SecsItemType.List, "L"),
        new(SecsItemType.A, "A"),
        new(SecsItemType.J, "J"),
        new(SecsItemType.B, "B"),
        new(SecsItemType.Boolean, "BOOL"),
        new(SecsItemType.I1, "I1"),
        new(SecsItemType.I2, "I2"),
        new(SecsItemType.I4, "I4"),
        new(SecsItemType.I8, "I8"),
        new(SecsItemType.F4, "F4"),
        new(SecsItemType.U1, "U1"),
        new(SecsItemType.U2, "U2"),
        new(SecsItemType.U4, "U4"),
        new(SecsItemType.U8, "U8"),
        new(SecsItemType.F8, "F8")
    ];
}

/// <summary>
/// 结构树的一行。包的是 StructureNode 的快照：结构增删、移动后整棵树重建，
/// 名称、描述和值编辑只浅刷新当前行，因此不需要监听 XElement 的变化。
/// </summary>
public sealed class StructureNodeViewModel : ObservableObject
{
    private readonly IReadOnlyDictionary<XElement, bool>? _expansionStates;
    private readonly bool _expandByDefault;
    private bool _childrenMaterialized;
    private bool _isExpanded;
    private bool _isSelected;
    private bool _isEditing;

    public StructureNodeViewModel(
        StructureNode node,
        StructureNodeViewModel? parent,
        MainViewModel owner,
        bool hasNextSibling = false,
        bool nextSiblingIsList = false,
        bool isDictionaryTree = false,
        IReadOnlyDictionary<XElement, bool>? expansionStates = null,
        bool expandByDefault = true)
    {
        Node = node;
        Element = node.Element;
        Parent = parent;
        HasNextSibling = hasNextSibling;
        ShowsSiblingGap = hasNextSibling
            && ((parent is null && isDictionaryTree)
                || node.ItemType == SecsItemType.List
                || nextSiblingIsList);
        IsDictionaryTree = isDictionaryTree;
        Owner = owner;
        _expansionStates = expansionStates;
        _expandByDefault = expandByDefault;
        _isExpanded = expansionStates is not null && expansionStates.TryGetValue(Element, out var expanded)
            ? expanded
            : parent is null || expandByDefault;
        owner.RegisterNode(this);

        if (_isExpanded)
        {
            EnsureChildren();
        }
        else if (node.Children.Count > 0)
        {
            // 只占位、不创建真正的子行。TreeView 由此知道这一层可以展开；
            // 首次展开时 EnsureChildren 会立刻用真实节点替换占位项。
            Children.Add(null!);
        }
    }

    private void EnsureChildren()
    {
        if (_childrenMaterialized)
        {
            return;
        }

        _childrenMaterialized = true;
        Children.Clear();
        for (var i = 0; i < Node.Children.Count; i++)
        {
            Children.Add(new StructureNodeViewModel(
                Node.Children[i],
                this,
                Owner,
                hasNextSibling: i < Node.Children.Count - 1,
                nextSiblingIsList: i < Node.Children.Count - 1
                    && Node.Children[i + 1].ItemType == SecsItemType.List,
                isDictionaryTree: IsDictionaryTree,
                expansionStates: _expansionStates,
                expandByDefault: _expandByDefault));
        }
    }

    /// <summary>已创建的界面节点数；折叠占位项不计入。给性能走查使用。</summary>
    public int MaterializedNodeCount =>
        1 + (_childrenMaterialized ? Children.Sum(child => child.MaterializedNodeCount) : 0);

    public StructureNode Node { get; private set; }

    public XElement Element { get; }

    public StructureNodeViewModel? Parent { get; }

    /// <summary>根节点没有父级，不画树形连接线。</summary>
    public bool HasParent => Parent is not null;

    /// <summary>同一父级下的最后一项：竖线画到这一行的分支点就结束，不再往下拖。</summary>
    public bool IsLastChild => Parent is { Children.Count: > 0 } && ReferenceEquals(Parent.Children[^1], this);

    /// <summary>同级后面还有节点。</summary>
    public bool HasNextSibling { get; }

    /// <summary>
    /// 子树底部是否留 8 DIP 空隙：只在同级里有列表 L 时留，
    /// 并列的 L 彼此疏离；同级叶子（如多个 A）保持紧凑，和父子间距一致。
    /// 字典树顶层条目各是一份独立定义，非末项一律留空。
    /// </summary>
    public bool ShowsSiblingGap { get; }

    public MainViewModel Owner { get; }

    public ObservableCollection<StructureNodeViewModel> Children { get; } = [];

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (value)
            {
                EnsureChildren();
            }

            SetProperty(ref _isExpanded, value);
        }
    }

    /// <summary>
    /// 就地编辑态：双击行或 F2 打开，点到这一行以外、选中换到别的节点、整棵树重建时关掉。
    /// 只管显不显示行内那两个框，不管提交时机——名称和值还是走 EditName / EditValue
    /// 那对 setter，边敲边写，和底部那两个框同一套语义（用户 2026-10-18 定）。
    /// </summary>
    public bool IsEditing
    {
        get => _isEditing;
        set => SetProperty(ref _isEditing, value);
    }

    /// <summary>
    /// TreeViewItem.IsSelected 双向绑到这里。选中变化要汇到 Owner 一处（由它按段落进对应那棵树），
    /// 否则右键菜单、快捷键和删除各自读到的"选中节点"会对不上。
    /// </summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value) && value)
            {
                Owner.OnNodeSelected(this);
            }
        }
    }

    /// <summary>这一行属于数据字典那棵树。</summary>
    public bool IsDictionaryTree { get; }

    /// <summary>色块上的字。未知类型原样显示元素名，让"v1 不编辑"的东西也看得见是什么。</summary>
    public string TypeLabel => Node.ElementName;

    public SolidColorBrush BadgeBrush => TypePalette.Of(Node.ItemType).Background;

    public SolidColorBrush BadgeBorderBrush => TypePalette.Of(Node.ItemType).Border;

    public SolidColorBrush BadgeForegroundBrush => TypePalette.Of(Node.ItemType).Foreground;

    public string DisplayName => Node.Name ?? string.Empty;

    public string Description => Node.Description;

    public bool HasDescription => Node.HasDescription;

    /// <summary>
    /// 树行的悬停文字。没有描述时保持原来的校验错误提示；
    /// 空描述不挂空提示，鼠标停上去不会弹一个空白小框。
    /// </summary>
    public string? RowToolTip => (HasDescription ? Description.Trim() : null, ValidationError) switch
    {
        (null, null) => null,
        (not null, null) => Description.Trim(),
        (null, not null) => ValidationError,
        _ => $"{Description.Trim()}{Environment.NewLine}{ValidationError}"
    };

    /// <summary>树行上的值摘要。大值只报大小，不把整段正文拉进界面；数组末尾点个数的标记，行内不用点开就知道填了几项。</summary>
    public string ValuePreview => Node.ItemType switch
    {
        SecsItemType.List or null => string.Empty,
        _ when Node.IsLargeValue => Loc.T($"{Node.ValueSizeText} · 大值", $"{Node.ValueSizeText} · large value", $"{Node.ValueSizeText} · 큰 값"),
        _ when Node.IsArray => Loc.T($"{OneLine(Node.ValueText)} · {Node.Items.Count} 个值", $"{OneLine(Node.ValueText)} · {Node.Items.Count} values", $"{OneLine(Node.ValueText)} · 값 {Node.Items.Count}개"),
        _ => OneLine(Node.SingleValue)
    };

    public bool IsLargeValue => Node.IsLargeValue;

    /// <summary>大值在底部那一栏显示的说明。正文本身不进任何 TextBox。</summary>
    public string LargeValueSummary => Node.IsLargeValue
        ? Loc.T($"{Node.ElementName} 值 {Node.ValueSizeText}，不进输入框。", $"{Node.ElementName} value {Node.ValueSizeText}; not shown in the editor.", $"{Node.ElementName} 값 {Node.ValueSizeText}, 입력 상자에 넣지 않습니다.")
        : string.Empty;

    public bool ShowsLargeValuePanel => Node.IsValueEditable && Node.IsLargeValue;

    public bool IsInvalid => Node.ValidationError is not null;

    public string? ValidationError => Node.ValidationError;

    // ---------- 菜单可见性 ----------

    /// <summary>
    /// 这一行允不允许加子项。判断直接借 Core 的 CanAddChild，和 AddChildCommand 的
    /// CanExecute 同源——菜单显示不显示、点下去生不生效，必须是同一条规则。
    /// 空 &lt;Structure&gt; 也算可以，那是新建消息搭出第一个节点的唯一入口。
    /// </summary>
    public bool CanAddChild => StructureEditor.CanAddChild(Element);

    /// <summary>一条消息只有一个根，根节点上没有同级可加。</summary>
    public bool CanAddSibling => StructureEditor.CanAddSibling(Element);

    public Visibility AddChildVisibility => CanAddChild ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>字典页的新增条目统一走工具栏「新增数据」，右键不再提供同级入口。</summary>
    public bool ShowsAddSibling => CanAddSibling && !IsDictionaryTree;

    public Visibility AddSiblingVisibility => ShowsAddSibling ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>两个添加项都收起来时，分隔线不能一个人留在菜单顶上。</summary>
    public Visibility AddSeparatorVisibility =>
        CanAddChild || ShowsAddSibling ? Visibility.Visible : Visibility.Collapsed;

    // ---------- 属性编辑 ----------

    /// <summary>Boolean 的下拉只有两个合法值，从源头就不让填出错的。</summary>
    public IReadOnlyList<string> BooleanOptions { get; } = ["True", "False"];

    /// <summary>下拉只给两个合法值，从源头就不让填出错；数组不走下拉，用文本框按空格分隔编辑。</summary>
    /// <summary>
    /// Boolean 只有单值走下拉。判据用「值里有没有空格」而不是值的个数：属性框边敲边写，
    /// 刚打完 True 再打一个空格那一下值仍是单项，按个数判会当场把文本框换成下拉，光标和空格一起丢。
    /// </summary>
    public bool IsBoolean => Node.ItemType == SecsItemType.Boolean && !Node.ValueText.Contains(' ');

    /// <summary>A / J 的回车留给换行，不给收框。框几行高看值里有没有换行，见 <see cref="IsTallValueEditor"/>。</summary>
    public bool IsMultiLineValue => Node.ItemType is SecsItemType.A or SecsItemType.J;

    /// <summary>
    /// 值里真有换行才给两行高。之前按类型判，A 哪怕只装「R01」也占两行，白吃掉一截中间栏；
    /// 敲回车时值立刻带上换行，这一条跟着变，框就在按下回车那一下长出来。
    /// </summary>
    public bool IsTallValueEditor => IsMultiLineValue && EditValue.Contains('\n');

    public bool ShowsValueEditor => Node.IsValueEditable && !IsBoolean && !Node.IsLargeValue;

    public bool ShowsBooleanEditor => Node.IsValueEditable && IsBoolean;

    public bool ShowsValueNote => !Node.IsValueEditable;

    /// <summary>没有值可编辑时，值那一栏显示的说明文字。</summary>
    public string ValueNote => Node.ItemType switch
    {
        SecsItemType.List => Loc.T($"子项 {Node.Children.Count} 个", $"{Node.Children.Count} children", $"하위 항목 {Node.Children.Count}개"),
        _ => Loc.T("未知元素类型，v1 不编辑。", "Unknown element type; not editable in v1.", "알 수 없는 요소 형식이라 v1에서는 편집할 수 없습니다.")
    };

    /// <summary>
    /// 值输入框的悬停说明。有问题先报问题，没问题才讲怎么填——数组这一条不写出来，
    /// 用户看不出这个框能装多个值（第 5 条修改意见要的就是这个能力）。
    /// </summary>
    public string? ValueEditorTip => ValidationError ?? (Node.IsLargeValue
        ? Loc.T("值太长，不在输入框展开。", "Value is too long to expand in the editor.", "값이 너무 길어 입력 상자에서 펼치지 않습니다.")
        : Node.ItemType switch
        {
            SecsItemType.A or SecsItemType.J => Loc.T("文本，可换行。", "Text; line breaks allowed.", "텍스트, 줄바꿈 가능."),
            SecsItemType.B => Loc.T("十六进制字节，空格分隔；0x 前缀自动去掉，负数按二补码转换。", "Hex bytes separated by spaces; 0x prefix is stripped and negatives convert to two's complement.", "16진수 바이트, 공백으로 구분; 0x 접두어는 자동 제거되고 음수는 2의 보수로 변환됩니다."),
            SecsItemType.Boolean => Loc.T("True / False，也可以直接打 0 或 1；多个值用空格分隔。", "True / False, or 0 / 1; separate multiple values with spaces.", "True / False, 또는 0이나 1; 여러 값은 공백으로 구분합니다."),
            _ when Node.CanHoldArray => Loc.T("多值以空格分隔，如 0 0 1。", "Separate multiple values with spaces, e.g. 0 0 1.", "여러 값은 공백으로 구분합니다. 예: 0 0 1."),
            _ => null
        });

    public string EditName
    {
        get => DisplayName;
        set
        {
            if (value == EditName)
            {
                return;
            }

            StructureEditor.SetName(Element, value);
            RefreshSnapshot();
            Owner.OnStructureEdited(this);
        }
    }

    /// <summary>
    /// 元素描述只在底部那个小框里编辑：它不参与 SML 生成，也不影响发送，
    /// 所以不走 OnStructureEdited 那套预览刷新，失焦提交一次就够。
    /// </summary>
    public string EditDescription
    {
        get => Description;
        set
        {
            var trimmed = value?.Trim() ?? string.Empty;
            if (string.Equals(trimmed, Description.Trim(), StringComparison.Ordinal))
            {
                return;
            }

            StructureEditor.SetDescription(Element, value);
            RefreshSnapshot();
        }
    }

    public string EditValue
    {
        // 大值不给绑定值：就算框已经折叠，WPF 仍会把 Text 送进控件，几十兆文本照样要排版。
        get => Node.IsValueEditable && !Node.IsLargeValue ? Node.ValueText : string.Empty;
        set
        {
            if (!Node.IsValueEditable || Node.IsLargeValue || value == EditValue)
            {
                return;
            }

            StructureEditor.SetValue(Element, value);
            RefreshSnapshot();
            Owner.OnStructureEdited(this);
        }
    }

    /// <summary>
    /// 收框或失焦时改一次值。不能放进 EditValue 的 setter 里逐字转换：
    /// B 敲 '-' 的时候后面的数字还没输入，值就已经被改写，-45 永远打不进来；0x 也会在刚敲完 0
    /// 的那一下被拆开。Boolean 同理——刚打完 1 想接着打「1 0」的第二项，逐字转会把这一项先变成 True。
    /// </summary>
    public void CommitValue()
    {
        if (Node.IsLargeValue)
        {
            return;
        }

        var converted = NormalizeValue(EditValue);
        if (converted != EditValue)
        {
            EditValue = converted;
        }
    }

    /// <summary>按类型收一次值：B 去 0x、负数换二补码；Boolean 把 0/1 和小写换成 True/False。别的类型原样返回。</summary>
    private string NormalizeValue(string value) => Node.ItemType switch
    {
        SecsItemType.B => StructureNode.NormalizeBinaryText(value),
        SecsItemType.Boolean => StructureNode.NormalizeBooleanText(value),
        _ => value,
    };

    /// <summary>
    /// Boolean 的下拉框不能打字（界面样式只做非可编辑那一种），所以在这里接住 0 和 1：
    /// 按一下就换值，省得每次去下拉里挑。别的按键交回下拉自己的逐项检索。
    /// </summary>
    public bool TryApplyBooleanKey(string? text)
    {
        if (!ShowsBooleanEditor || text is not ("0" or "1"))
        {
            return false;
        }

        EditValue = text == "0" ? "False" : "True";
        return true;
    }

    /// <summary>
    /// 收框或失焦时去掉名字首尾的空格。不能放进 EditName 的 setter 逐字 trim：
    /// 刚敲下的那个空格是下一个词的开头，逐字 trim 会把「A B」打成「AB」。
    /// 返回 trim 之后的名字，没去成任何东西时返回 null，调用方据此决定要不要说一句话。
    /// </summary>
    public string? CommitName()
    {
        var stored = Node.Name ?? string.Empty;
        var trimmed = stored.Trim();
        if (trimmed.Length == stored.Length)
        {
            return null;
        }

        StructureEditor.SetName(Element, trimmed);
        RefreshSnapshot();
        Owner.OnStructureEdited(this);
        return trimmed;
    }

    /// <summary>
    /// 整段替换值。给大值用：正文不经过输入框绑定，直接写进 XML，
    /// 免得 WPF 先把它塞进 TextBox 再排版。B 的 0x 前缀、Boolean 的 0/1 在这里就去掉，
    /// 导出的 SXML 保持 SecsExpress 那种写法。
    /// </summary>
    public bool ReplaceValueText(string text)
    {
        if (!Node.IsValueEditable)
        {
            return false;
        }

        var stored = NormalizeValue(text);
        if (!StructureEditor.SetValue(Element, stored))
        {
            return false;
        }

        RefreshSnapshot();
        Owner.OnStructureEdited(this);
        return true;
    }

    /// <summary>
    /// 名字或值改完后 XElement 变了，但 VM 包的是构造时的快照。只重建自己这一行再通知，
    /// 比整棵树重建便宜，也不会把属性输入框的光标弄丢。
    /// 值的形状变了，用哪几个编辑控件也跟着变（Boolean 单值走下拉、数组走文本框），
    /// 所以那几个可见性也要一起报，不然界面会停在错的那一个控件上。
    /// </summary>
    public void RefreshSnapshot()
    {
        Node = Node.CreateShallowSnapshot();
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(EditDescription));
        OnPropertyChanged(nameof(RowToolTip));
        OnPropertyChanged(nameof(ValuePreview));
        OnPropertyChanged(nameof(IsInvalid));
        OnPropertyChanged(nameof(ValidationError));
        OnPropertyChanged(nameof(EditName));
        OnPropertyChanged(nameof(EditValue));
        OnPropertyChanged(nameof(IsBoolean));
        OnPropertyChanged(nameof(IsMultiLineValue));
        OnPropertyChanged(nameof(IsTallValueEditor));
        OnPropertyChanged(nameof(ShowsValueEditor));
        OnPropertyChanged(nameof(ShowsBooleanEditor));
        OnPropertyChanged(nameof(ShowsValueNote));
        OnPropertyChanged(nameof(ValueNote));
        OnPropertyChanged(nameof(ValueEditorTip));
        OnPropertyChanged(nameof(IsLargeValue));
        OnPropertyChanged(nameof(LargeValueSummary));
        OnPropertyChanged(nameof(ShowsLargeValuePanel));
        OnPropertyChanged(nameof(AutomationName));
    }

    /// <summary>
    /// 树行的自动化名称。不给的话 UIA 拿到的名字是 VM 的 ToString，
    /// 界面走查和读屏软件都读不出这一行是什么。
    /// </summary>
    public string AutomationName =>
        string.Join(' ', new[] { TypeLabel, DisplayName, ValuePreview }.Where(part => part.Length > 0));

    private static string OneLine(string value)
    {
        // 只摊平前 40 个字符：大值摘要每次刷新都会读这里，不能为一行预览扫整段正文。
        if (value.Length <= 40)
        {
            return value.Replace('\r', ' ').Replace('\n', ' ');
        }

        var flat = value[..40].Replace('\r', ' ').Replace('\n', ' ');
        return $"{flat}…";
    }
}
