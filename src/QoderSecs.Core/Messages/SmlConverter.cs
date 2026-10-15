using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Secs4Net;
using Secs4Net.Sml;

namespace QoderSecs.Core.Messages;

public static class SmlConverter
{
    public static bool TryToSml(MessageEntry entry, out string sml, out string? error)
    {
        sml = string.Empty;
        if (!TryToMessage(entry, out var message, out error))
        {
            return false;
        }

        using (message)
        {
            sml = SmlWriter.ToSml(message);
        }

        return true;
    }

    /// <summary>把库里的消息变成一条待发送的 SECS 消息；值不合法时返回 false 并给出原因。</summary>
    public static bool TryToMessage(
        MessageEntry entry,
        [NotNullWhen(true)] out SecsMessage? message,
        [NotNullWhen(false)] out string? error)
    {
        message = null;
        error = null;

        Item? item = null;
        var root = StructureNode.FromStructure(entry.Structure);
        if (root is not null && !TryToItem(root, out item, out error))
        {
            return false;
        }

        // 名称不写进 SecsMessage：SmlWriter 会把它加在第一行，那种形式既不像 SML 也粘不回来。
        var built = new SecsMessage((byte)entry.Stream, (byte)entry.Function, entry.WBit);
        if (item is not null)
        {
            built.SecsItem = item;
        }

        message = built;
        return true;
    }

    private static bool TryToItem(
        StructureNode node,
        out Item? item,
        [NotNullWhen(false)] out string? error)
    {
        item = null;
        error = null;
        if (node.ValidationError is not null)
        {
            error = node.ValidationError;
            return false;
        }

        var value = node.SingleValue;
        var culture = CultureInfo.InvariantCulture;
        switch (node.ItemType)
        {
            case SecsItemType.List:
                var children = new List<Item>();
                foreach (var child in node.Children)
                {
                    if (!TryToItem(child, out var childItem, out error))
                    {
                        return false;
                    }

                    children.Add(childItem!);
                }

                item = Item.L(children);
                return true;
            case SecsItemType.A:
                item = Item.A(value);
                return true;
            case SecsItemType.J:
                item = Item.J(value);
                return true;
            case SecsItemType.B:
                item = Item.B(Convert.FromHexString(StructureNode.NormalizeBinary(value)));
                return true;
            case SecsItemType.Boolean:
                item = Item.Boolean([bool.Parse(value)]);
                return true;
            case SecsItemType.I1:
                item = Item.I1([sbyte.Parse(value, culture)]);
                return true;
            case SecsItemType.I2:
                item = Item.I2([short.Parse(value, culture)]);
                return true;
            case SecsItemType.I4:
                item = Item.I4([int.Parse(value, culture)]);
                return true;
            case SecsItemType.I8:
                item = Item.I8([long.Parse(value, culture)]);
                return true;
            case SecsItemType.U1:
                item = Item.U1([byte.Parse(value, culture)]);
                return true;
            case SecsItemType.U2:
                item = Item.U2([ushort.Parse(value, culture)]);
                return true;
            case SecsItemType.U4:
                item = Item.U4([uint.Parse(value, culture)]);
                return true;
            case SecsItemType.U8:
                item = Item.U8([ulong.Parse(value, culture)]);
                return true;
            case SecsItemType.F4:
                item = Item.F4([float.Parse(value, culture)]);
                return true;
            case SecsItemType.F8:
                item = Item.F8([double.Parse(value, culture)]);
                return true;
            default:
                error = $"未知元素类型「{node.ElementName}」，v1 不编辑。";
                return false;
        }
    }
}
