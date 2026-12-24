using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using QoderSecs.Core.Messages;

namespace QoderSecs.App;

/// <summary>
/// 左栏消息签名徽标的底色：按 Function 奇偶性分组，每组两种浅色。
/// 奇数 F 用浅蓝/浅绿，偶数 F 用浅紫/浅橙；
/// 同一 SxFy 永远同一色，同奇偶内不同 SxFy 按消息库顺序在两种颜色间交替。
/// 行背景保持中性，颜色只留在小徽标上，降低大面积色块造成的视觉噪音。
/// </summary>
public sealed class SignatureBackgroundConverter : IValueConverter
{
    private static readonly SolidColorBrush[] OddBrushes =
    {
        CreateBrush(FromHsl(210, 0.55, 0.915)),
        CreateBrush(FromHsl(140, 0.45, 0.915))
    };

    private static readonly SolidColorBrush[] EvenBrushes =
    {
        CreateBrush(FromHsl(270, 0.50, 0.92)),
        CreateBrush(FromHsl(30, 0.80, 0.91))
    };

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not MessageEntry entry)
        {
            return Brushes.Transparent;
        }

        var palette = (entry.Function & 1) == 0 ? EvenBrushes : OddBrushes;
        return palette[entry.ColorSlot & 1];
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static SolidColorBrush CreateBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color FromHsl(double hueDegrees, double saturation, double lightness)
    {
        var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var sector = hueDegrees / 60.0;
        var secondary = chroma * (1 - Math.Abs(sector % 2 - 1));
        var (r, g, b) = (int)sector switch
        {
            0 => (chroma, secondary, 0.0),
            1 => (secondary, chroma, 0.0),
            2 => (0.0, chroma, secondary),
            3 => (0.0, secondary, chroma),
            4 => (secondary, 0.0, chroma),
            _ => (chroma, 0.0, secondary)
        };
        var match = lightness - chroma / 2;
        return Color.FromRgb(ToByte(r + match), ToByte(g + match), ToByte(b + match));
    }

    private static byte ToByte(double channel) => (byte)Math.Round(Math.Clamp(channel, 0, 1) * 255);
}
