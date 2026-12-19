using System.Windows.Media;
using QoderSecs.Core.Messages;

namespace QoderSecs.App;

/// <summary>
/// 元素类型的那套颜色，结构树的色块和类型下拉的色条共用一份。
/// 分开写两份的话，下拉里 U4 是蓝的、树里是另一个蓝，对照起来反而更乱。
/// </summary>
public static class TypePalette
{
    public static SolidColorBrush List { get; } = Frozen(0x5E, 0x6E, 0x80);

    public static SolidColorBrush Text { get; } = Frozen(0x1A, 0x87, 0x54);

    public static SolidColorBrush Binary { get; } = Frozen(0xC4, 0x7A, 0x10);

    public static SolidColorBrush Boolean { get; } = Frozen(0x7F, 0x4B, 0xC0);

    public static SolidColorBrush Unknown { get; } = Frozen(0x94, 0xA0, 0xA8);

    public static SolidColorBrush Numeric { get; } = Frozen(0x2E, 0x6F, 0xB0);

    public static SolidColorBrush Of(SecsItemType? type) => type switch
    {
        SecsItemType.List => List,
        SecsItemType.A or SecsItemType.J => Text,
        SecsItemType.B => Binary,
        SecsItemType.Boolean => Boolean,
        null => Unknown,
        _ => Numeric
    };

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
