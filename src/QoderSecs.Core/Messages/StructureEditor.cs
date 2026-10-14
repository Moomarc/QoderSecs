using System.Xml.Linq;

namespace QoderSecs.Core.Messages;

/// <summary>
/// 结构树的增删。直接改 XElement——StructureNode 包的就是 XDocument 里的活节点，
/// 改完 Export 立刻生效，不用重新解析消息库。
///
/// 代价是手上的 StructureNode 在构造时就把 Children 和 Values 拍成了快照，
/// 改完必须重新包一次才看得见新节点。
/// </summary>
public static class StructureEditor
{
    /// <summary>添加子项和添加同级新建的都是空 L。</summary>
    public static XElement NewElement() => new("L");

    /// <summary>
    /// 给 L 加一个子项。parent 是空的 &lt;Structure&gt; 时，加的是这条消息的根元素——
    /// 新消息的结构是空的，没有这个入口就永远建不出树。
    /// 返回 null 表示这个位置不允许加，界面用同一个判断决定菜单项灰不灰。
    /// </summary>
    public static XElement? AddChild(XElement parent)
    {
        if (parent.Name.LocalName == "Structure")
        {
            if (StructureNode.FromStructure(parent) is not null)
            {
                return null;
            }
        }
        else if (!IsList(parent))
        {
            return null;
        }

        var added = NewElement();
        parent.Add(added);
        return added;
    }

    /// <summary>
    /// 在同一个 L 里紧跟 element 之后插一个同级。根元素返回 null，因为一条消息只有一个根。
    /// </summary>
    public static XElement? AddSibling(XElement element)
    {
        var parent = element.Parent;
        if (parent is null || !IsList(parent))
        {
            return null;
        }

        var added = NewElement();
        element.AddAfterSelf(added);
        return added;
    }

    /// <summary>删掉 element。删根元素就是把这条消息的结构清空。</summary>
    public static bool Delete(XElement element)
    {
        if (element.Parent is null)
        {
            return false;
        }

        element.Remove();
        return true;
    }

    private static bool IsList(XElement element) =>
        SecsItemTypes.TryParse(element.Name.LocalName, out var type) && type == SecsItemType.List;
}
