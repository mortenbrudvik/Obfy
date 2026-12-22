using System.Globalization;
using System.Windows.Data;

namespace WpfRewriteLib.Converters;

public class TitleFormatterConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return $"FMT:{value}";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
