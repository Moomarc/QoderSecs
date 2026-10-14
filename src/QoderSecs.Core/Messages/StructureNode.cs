using System.Globalization;
using System.Xml.Linq;

namespace QoderSecs.Core.Messages;

public sealed class StructureNode
{
    public StructureNode(XElement element)
    {
        Element = element;
        ElementName = element.Name.LocalName;
        HasKnownType = SecsItemTypes.TryParse(ElementName, out var type);
        ItemType = HasKnownType ? type : null;
        Children = element.Elements()
            .Where(child => child.Name != "Value" && child.Name != "Maps")
            .Select(child => new StructureNode(child))
            .ToList();
        Values = element.Elements("Value").Select(value => value.Value).ToList();
    }

    public XElement Element { get; }

    public static StructureNode? FromStructure(XElement? structure)
    {
        var item = structure?.Elements()
            .FirstOrDefault(child => child.Name != "Value" && child.Name != "Maps");
        return item is null ? null : new StructureNode(item);
    }

    public string ElementName { get; }

    public SecsItemType? ItemType { get; }

    public bool HasKnownType { get; }

    public string? Name => Element.Attribute("Name")?.Value;

    public IReadOnlyList<StructureNode> Children { get; }

    public IReadOnlyList<string> Values { get; }

    public bool IsArray => Values.Count > 1;

    public bool IsEditable => HasKnownType && !IsArray;

    public string? ValidationError => Validate();

    private string? Validate()
    {
        if (!HasKnownType)
        {
            return $"未知元素类型「{ElementName}」，v1 不编辑。";
        }

        if (IsArray)
        {
            return "v1 不支持数值数组，保持原样不可编辑。";
        }

        var value = Values.Count == 0 ? null : Values[0];
        return ItemType switch
        {
            SecsItemType.List => Values.Count == 0 ? null : "L 不能带 <Value>。",
            SecsItemType.A or SecsItemType.J => null,
            SecsItemType.B => ValidateBinary(value),
            SecsItemType.Boolean => ValidateBoolean(value),
            _ => ValidateNumber(value)
        };
    }

    private string? ValidateNumber(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return $"{ElementName} 的值不能为空。";
        }

        var styles = NumberStyles.Float | NumberStyles.AllowThousands;
        var culture = CultureInfo.InvariantCulture;
        var ok = ItemType switch
        {
            SecsItemType.I1 => sbyte.TryParse(value, out _),
            SecsItemType.I2 => short.TryParse(value, out _),
            SecsItemType.I4 => int.TryParse(value, out _),
            SecsItemType.I8 => long.TryParse(value, out _),
            SecsItemType.U1 => byte.TryParse(value, out _),
            SecsItemType.U2 => ushort.TryParse(value, out _),
            SecsItemType.U4 => uint.TryParse(value, out _),
            SecsItemType.U8 => ulong.TryParse(value, out _),
            SecsItemType.F4 => float.TryParse(value, styles, culture, out _),
            SecsItemType.F8 => double.TryParse(value, styles, culture, out _),
            _ => false
        };

        return ok ? null : $"「{value}」不是合法的 {ElementName} 值。";
    }

    private static string? ValidateBinary(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (value.Length % 2 != 0 || value.Any(c => !Uri.IsHexDigit(c)))
        {
            return "B 的值必须是成对的十六进制字符。";
        }

        return null;
    }

    private static string? ValidateBoolean(string? value)
    {
        return bool.TryParse(value, out _) ? null : "Boolean 的值必须是 True 或 False。";
    }
}
