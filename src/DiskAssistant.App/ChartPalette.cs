using System.Windows.Media;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public static class ChartPalette
{
    public static Color GetColor(int familyIndex, int depthRing = 0, int siblingIndex = 0, bool isAggregate = false)
    {
        var rgb = ChartColorModel.GetFamilyColor(familyIndex, depthRing, siblingIndex, ThemeManager.IsDark, isAggregate);
        return Color.FromRgb(rgb.R, rgb.G, rgb.B);
    }

    public static SolidColorBrush GetBrush(int familyIndex, int depthRing = 0, int siblingIndex = 0, bool isAggregate = false)
    {
        return ThemeManager.FrozenBrush(GetColor(familyIndex, depthRing, siblingIndex, isAggregate));
    }

    public static Color BoostForFocus(Color color)
    {
        var boosted = ChartColorModel.BoostForFocus(new RgbColor(color.R, color.G, color.B), ThemeManager.IsDark);
        return Color.FromRgb(boosted.R, boosted.G, boosted.B);
    }

    public static Brush GetContrastTextBrush(Color fill)
    {
        var lum = ChartColorModel.RelativeLuminance(new RgbColor(fill.R, fill.G, fill.B));
        return lum < 0.42
            ? Brushes.White
            : ThemeManager.FrozenBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
    }

    public static Color Mix(Color a, Color b, double weightB)
    {
        var w = Math.Clamp(weightB, 0.0, 1.0);
        var inv = 1.0 - w;
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round(a.R * inv + b.R * w), 0, 255),
            (byte)Math.Clamp(Math.Round(a.G * inv + b.G * w), 0, 255),
            (byte)Math.Clamp(Math.Round(a.B * inv + b.B * w), 0, 255));
    }
}
