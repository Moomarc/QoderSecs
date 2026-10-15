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
            sml = ToSml(message);
        }

        return true;
    }

    /// <summary>
    /// 生成 SML 时抹掉名称：SmlWriter 会把名称写在首行，那种形式既不像 SML 也粘不回解析器。
    /// 名称由通信记录的 SecsHeader 承担，SECS-II 头里本来就没有名称字段。
    /// </summary>
    public static string ToSml(SecsMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        // 这份副本故意不 Dispose：SecsItem 属于调用方那条消息，Dispose 会把它一起释放掉。
        var nameless = new SecsMessage(message.S, message.F, message.ReplyExpected)
        {
            SecsItem = message.SecsItem
        };
        return SmlWriter.ToSml(nameless);
    }

    /// <summary>把库里的消息变成一条待发送的 SECS 消息；值不合法时返回 false 并给出原因。</summary>
    public static bool TryToMessage(
        MessageEntry entry,
        [NotNullWhen(true)] out SecsMessage? message,
        [NotNullWhen(false)] out string? error) => TryToMessage(entry, entry.WBit, out message, out error);

    /// <summary>
    /// W 位可以强制指定：自动回复发出去的是 Secondary，库里那条即使勾了 W 也不能带上线。
    /// </summary>
    public static bool TryToMessage(
        MessageEntry entry,
        bool replyExpected,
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

        var built = new SecsMessage((byte)entry.Stream, (byte)entry.Function, replyExpected)
        {
            Name = entry.Name
        };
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
