using System.Xml.Linq;
using QoderSecs.Core.Messages;

namespace QoderSecs.App.ViewModels;

/// <summary>
/// 消息结构与数据字典两条树的节点索引。只负责按 XML 引用登记、保存展开状态和定位节点，
/// 不知道消息库、选中规则或命令，避免这些职责继续集中在 MainViewModel。
/// </summary>
internal sealed class StructureTreeIndex
{
    private readonly Dictionary<XElement, StructureNodeViewModel> _structureNodes =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<XElement, StructureNodeViewModel> _entryNodes =
        new(ReferenceEqualityComparer.Instance);

    public static bool IsEntry(XElement element) =>
        SecsSections.Of(element) == SecsSection.Dictionary;

    public IReadOnlyDictionary<XElement, bool> CaptureExpansionStates(bool entryTree) =>
        Registry(entryTree).Values.ToDictionary<StructureNodeViewModel, XElement, bool>(
            node => node.Element,
            node => node.IsExpanded,
            ReferenceEqualityComparer.Instance);

    public void Clear(bool entryTree) => Registry(entryTree).Clear();

    public void Register(StructureNodeViewModel node)
    {
        ArgumentNullException.ThrowIfNull(node);
        Registry(IsEntry(node.Element)).Add(node.Element, node);
    }

    public StructureNodeViewModel? Find(XElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var registry = Registry(IsEntry(element));
        if (registry.TryGetValue(element, out var materialized))
        {
            return materialized;
        }

        // 找最近的已物化祖先，同时记下 XML 路径。之后只展开这条路径，
        // 不扫描无关子树，也不使用内容等价的 XElement 代替引用身份。
        var path = new Stack<XElement>();
        StructureNodeViewModel? ancestor = null;
        for (var current = element; current is not null; current = current.Parent)
        {
            path.Push(current);
            if (registry.TryGetValue(current, out ancestor))
            {
                break;
            }
        }

        if (ancestor is null)
        {
            return null;
        }

        path.Pop();
        var currentNode = ancestor;
        while (path.Count > 0)
        {
            currentNode.IsExpanded = true;
            var childElement = path.Pop();
            var child = currentNode.Children.FirstOrDefault(
                candidate => ReferenceEquals(candidate.Element, childElement));
            if (child is null)
            {
                return null;
            }

            currentNode = child;
        }

        return currentNode;
    }

    private Dictionary<XElement, StructureNodeViewModel> Registry(bool entryTree) =>
        entryTree ? _entryNodes : _structureNodes;
}
