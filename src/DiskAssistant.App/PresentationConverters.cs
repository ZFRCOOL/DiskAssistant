using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using DiskAssistant.Core;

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
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        ThemeManager.GetBrush("SubtleFillBrush");

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BadgeBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var kind = value?.ToString() ?? "info";
        var mode = parameter?.ToString()?.ToLowerInvariant() ?? "fg";

        var isVerdict = mode.StartsWith("verdict-", StringComparison.Ordinal);
        var slot = isVerdict ? mode["verdict-".Length..] : mode;

        var key = (kind, slot) switch
        {
            ("safe", "bg") => "SafeSoftBgBrush",
            ("safe", "border") => "SafeBorderBrush",
            ("safe", _) => "SafeTextBrush",

            ("danger", "bg") => "DangerSoftBgBrush",
            ("danger", "border") => "DangerBorderBrush",
            ("danger", _) => "DangerTextBrush",

            ("attention", "bg") => "WarnSoftBgBrush",
            ("attention", "border") => "WarnBorderBrush",
            ("attention", _) => "WarnTextBrush",

            (_, "bg") when isVerdict => "SubtleFillBrush",
            (_, "border") when isVerdict => "CardBorderBrush",
            (_, "fg") when isVerdict => "InkSecondaryBrush",

            // V2.1 降噪规则：常规 warn/info 列表行不渲染实心底块与描边，仅素雅灰字
            (_, "bg") => "",
            (_, "border") => "",
            _ => "InkMutedBrush"
        };

        return key.Length == 0 ? Brushes.Transparent : ThemeManager.GetBrush(key);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class NodeGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not ScanNode node) return "\uE8A5";
        if (node.LinkTarget != null) return "\uE71B";
        if (node.IsDirectory) return "\uE8B7";

        var ext = Path.GetExtension(node.Name).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".mkv" or ".mov" or ".avi" or ".flv" or ".ts" or ".webm" or ".wmv" or ".m4v" or ".rec" or ".braw" => "\uE8B2",
            ".exe" or ".msi" or ".msix" or ".appx" or ".zip" or ".rar" or ".7z" or ".iso" or ".tar" or ".gz" or ".vsix" or ".cab" => "\uE7B8",
            ".gguf" or ".safetensors" or ".ckpt" or ".pt" or ".pth" or ".onnx" => "\uE950",
            _ => "\uE8A5"
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class RelativePercentConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2) return 0d;

        double current = values[0] switch
        {
            long l => l,
            int i => i,
            double d => d,
            _ => 0d
        };

        double max = values[1] switch
        {
            long l => l,
            int i => i,
            double d => d,
            _ => 0d
        };

        if (current <= 0 || max <= 0) return 0d;
        return Math.Clamp(current * 100d / max, 1.5d, 100d);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class IsGrowthSurgeConverter : IValueConverter
{
    private const long SurgeThreshold = 50L * 1024 * 1024;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is long bytes && bytes >= SurgeThreshold;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class NullOrEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.IsNullOrWhiteSpace(value?.ToString()) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class TreeIndentConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var depth = value is int d ? d : 0;
        return new Thickness(Math.Max(0, depth) * 16, 0, 0, 0);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BoolToExpandGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? "\uE70D" : "\uE76C";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class FamilyColorBrushConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 5)
            return ThemeManager.GetBrush("ChartTonal2");

        var familyIndex = values[0] is int f ? f : -1;
        var depth = values[1] is int d ? d : 0;
        var siblingIndex = values[2] is int s ? s : 0;
        var badgeKind = values[3]?.ToString() ?? "";
        var isOverflow = values[4] is true;

        if (badgeKind == "safe")
            return ThemeManager.GetBrush("SafeFocalBrush");
        if (isOverflow || familyIndex < 0)
            return ThemeManager.GetBrush("ChartTonal2");

        return ChartPalette.GetBrush(familyIndex, depth, siblingIndex);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
