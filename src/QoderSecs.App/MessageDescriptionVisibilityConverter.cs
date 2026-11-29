using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace QoderSecs.App;

public sealed class MessageDescriptionVisibilityConverter : IMultiValueConverter
{
    private const double AutoReplyWidth = 200;
    private const double DescriptionMargin = 8;
    private const double ActionWidth = 98;
    private const double MinimumEditorWidth = 96;

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not double rowWidth)
        {
            return Visibility.Visible;
        }

        var cancelVisible = values[1] is Visibility.Collapsed or Visibility.Hidden
            ? 0
            : ActionWidth;
        var available = rowWidth - AutoReplyWidth - DescriptionMargin - ActionWidth - cancelVisible;
        return available >= MinimumEditorWidth ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
