using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace DiskAssistant.App;

public sealed class InitialConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var name = value?.ToString()?.Trim();
        return string.IsNullOrEmpty(name) ? "·" : StringInfo.GetNextTextElement(name).ToUpperInvariant();
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class IconBrushConverter : IValueConverter
{
    private static readonly string[] Colors = ["#E8F0FA", "#EAEAF6", "#E4F0E8", "#F6ECDF", "#F4E7E9"];
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var name = value?.ToString() ?? "";
        var sum = name.Aggregate(0, (total, character) => (total + character) % Colors.Length);
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(Colors[sum])!;
        brush.Freeze();
        return brush;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BadgeBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var kind = value?.ToString() ?? "info";
        var isForeground = string.Equals(parameter?.ToString(), "fg", StringComparison.OrdinalIgnoreCase);
        var hex = (kind, isForeground) switch
        {
            ("safe", true) => "#1F6E58",
            ("safe", false) => "#E5F3EB",
            ("warn", true) => "#9C5B10",
            ("warn", false) => "#FFF3DC",
            ("danger", true) => "#A5342B",
            ("danger", false) => "#FDEAEA",
            (_, true) => "#5E6D64",
            _ => "#EEF2EE"
        };
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
