using System.Windows.Media;
using QoderSecs.Core.Messages;

namespace QoderSecs.App;

/// <summary>元素类型的徽标底色、描边和文字色，三个值一起取，避免各自配错。</summary>
public readonly record struct TypeTone(SolidColorBrush Background, SolidColorBrush Border, SolidColorBrush Foreground);

/// <summary>
/// 元素类型的那套颜色，结构树的色块和类型下拉的色条共用一份。
/// 分开写两份的话，下拉里 U4 是蓝的、树里是另一个蓝，对照起来反而更乱。
/// 用浅底深字的低饱和配色，压过墨青主色的存在感，不抢名称和值。
/// </summary>
public static class TypePalette
{
    public static TypeTone List { get; } = Tone(0xE6, 0xEC, 0xEE, 0xCF, 0xDB, 0xDF, 0x37, 0x4B, 0x52);

    public static TypeTone Text { get; } = Tone(0xE2, 0xF1, 0xEA, 0xC3, 0xDE, 0xD2, 0x1F, 0x60, 0x48);

    public static TypeTone Binary { get; } = Tone(0xF6, 0xED, 0xDC, 0xE7, 0xD6, 0xB4, 0x7A, 0x50, 0x0F);

    public static TypeTone Boolean { get; } = Tone(0xEE, 0xE8, 0xF5, 0xD9, 0xCC, 0xE8, 0x5A, 0x3C, 0x87);

    public static TypeTone Unknown { get; } = Tone(0xEE, 0xF1, 0xF2, 0xDC, 0xE2, 0xE4, 0x5C, 0x6E, 0x73);

    public static TypeTone Numeric { get; } = Tone(0xE8, 0xEA, 0xF7, 0xCD, 0xD2, 0xEA, 0x3F, 0x4E, 0x8A);

    public static TypeTone Of(SecsItemType? type) => type switch
    {
        SecsItemType.List => List,
        SecsItemType.A or SecsItemType.J => Text,
        SecsItemType.B => Binary,
        SecsItemType.Boolean => Boolean,
        null => Unknown,
        _ => Numeric
    };

    private static TypeTone Tone(
        byte backR, byte backG, byte backB,
        byte lineR, byte lineG, byte lineB,
        byte inkR, byte inkG, byte inkB) =>
        new(Frozen(backR, backG, backB), Frozen(lineR, lineG, lineB), Frozen(inkR, inkG, inkB));

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
