using System.Collections.Concurrent;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using QoderSecs.Core.Messages;

namespace QoderSecs.App;

/// <summary>
/// 左栏每条消息的底色：只由 (Stream, Function) 决定，同一个 SxFy 永远同一色，
/// 相邻的 Function 色相按黄金角错开，S1F1 / S1F2 / S1F3 一眼能分开。
/// 极浅的粉彩色，不抢正文的对比度；选中与悬停仍由行模板的触发器盖掉。
/// </summary>
public sealed class SignatureBackgroundConverter : IValueConverter
{
    private const double Saturation = 0.62;
    private const double Lightness = 0.915;
    private const double GoldenAngle = 137.508;
    private static readonly ConcurrentDictionary<(int Stream, int Function), SolidColorBrush> Cache = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not MessageEntry entry)
        {
            return Brushes.Transparent;
        }

        return Cache.GetOrAdd((entry.Stream, entry.Function), static key => CreateBrush(key.Stream, key.Function));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    internal static Color ColorFor(int stream, int function)
    {
        var hue = stream * 100 + function;
        var degrees = hue * GoldenAngle % 360.0;
        return FromHsl(degrees, Saturation, Lightness);
    }

    private static SolidColorBrush CreateBrush(int stream, int function)
    {
        var brush = new SolidColorBrush(ColorFor(stream, function));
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
