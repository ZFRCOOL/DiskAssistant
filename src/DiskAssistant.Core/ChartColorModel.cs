namespace DiskAssistant.Core;

public readonly record struct RgbColor(byte R, byte G, byte B);

public readonly record struct HslColor(double H, double S, double L);

public static class ChartColorModel
{
    public const int FamilyCount = 12;

    private static readonly RgbColor[] LightFamilies =
    [
        FromHex(0x4C6EF5), // 靛海蓝
        FromHex(0x15AABF), // 青碧蓝
        FromHex(0xF59F00), // 琥珀金
        FromHex(0xF76707), // 珊瑚橙
        FromHex(0x7950F2), // 紫罗兰
        FromHex(0x40C057), // 草木绿
        FromHex(0xE64980), // 玫瑰洋红
        FromHex(0x228BE6), // 天青蓝
        FromHex(0xE8590C), // 赤陶橙
        FromHex(0x82C91E), // 青柠绿
        FromHex(0xBE4BDB), // 丁香紫
        FromHex(0x3BC9DB)  // 钢青蓝
    ];

    private static readonly RgbColor[] DarkFamilies =
    [
        FromHex(0x5C7CFA),
        FromHex(0x22B8CF),
        FromHex(0xFCC419),
        FromHex(0xFF922B),
        FromHex(0x9775FA),
        FromHex(0x51CF66),
        FromHex(0xF06595),
        FromHex(0x339AF0),
        FromHex(0xFF6B6B),
        FromHex(0x94D82D),
        FromHex(0xCC5DE8),
        FromHex(0x66D9E8)
    ];

    private static readonly RgbColor LightAggregate = FromHex(0x94A3B8);
    private static readonly RgbColor DarkAggregate = FromHex(0x475569);

    public static RgbColor GetFamilyColor(
        int familyIndex,
        int depthRing,
        int siblingIndex,
        bool isDarkTheme,
        bool isAggregate = false)
    {
        if (isAggregate && depthRing <= 0)
            return isDarkTheme ? DarkAggregate : LightAggregate;

        var safeFamily = Math.Abs(familyIndex);
        var baseIndex = safeFamily % FamilyCount;
        var cycle = safeFamily / FamilyCount;
        var palette = isDarkTheme ? DarkFamilies : LightFamilies;
        var (h, s, l) = RgbToHsl(palette[baseIndex]);

        if (cycle > 0)
        {
            h = NormalizeHue(h + cycle * 11.0);
            l += cycle % 2 == 1 ? 0.06 : -0.05;
            s = Math.Clamp(s, 0.42, 0.85);
            l = isDarkTheme ? Math.Clamp(l, 0.30, 0.72) : Math.Clamp(l, 0.36, 0.78);
        }

        if (isAggregate && depthRing > 0)
        {
            var aggS = 0.18;
            var aggL = isDarkTheme
                ? Math.Clamp(l - 0.16, 0.22, 0.46)
                : Math.Clamp(l + 0.22, 0.68, 0.86);
            return HslToRgb(h, aggS, aggL);
        }

        if (depthRing > 0)
        {
            var clampedDepth = Math.Min(depthRing, 3);
            if (isDarkTheme)
            {
                l -= 0.055 * clampedDepth;
                s -= 0.03 * clampedDepth;
            }
            else
            {
                l += 0.065 * clampedDepth;
                s -= 0.04 * clampedDepth;
            }

            var safeSibling = Math.Abs(siblingIndex);
            h = NormalizeHue(h + ((safeSibling % 3) - 1) * 5.0);
            l += (safeSibling % 2 == 0 ? 0.04 : -0.045) + (((safeSibling / 2) % 3) - 1) * 0.015;

            s = Math.Clamp(s, 0.28, 0.88);
            l = isDarkTheme ? Math.Clamp(l, 0.24, 0.72) : Math.Clamp(l, 0.38, 0.84);
        }

        return HslToRgb(h, s, l);
    }

    public static RgbColor BoostForFocus(RgbColor color, bool isDarkTheme)
    {
        var (h, s, l) = RgbToHsl(color);
        if (s > 0.08)
            s = isDarkTheme ? Math.Clamp(s + 0.04, 0.0, 0.84) : Math.Clamp(s + 0.09, 0.0, 0.94);

        l = isDarkTheme
            ? Math.Clamp(l + 0.07, 0.28, 0.78)
            : Math.Clamp(l + (l > 0.70 ? -0.07 : 0.06), 0.30, 0.86);

        return HslToRgb(h, s, l);
    }

    public static double RelativeLuminance(RgbColor color)
    {
        static double Linearize(byte channel)
        {
            var c = channel / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(color.R) + 0.7152 * Linearize(color.G) + 0.0722 * Linearize(color.B);
    }

    public static HslColor RgbToHsl(RgbColor color)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;

        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var l = (max + min) / 2.0;

        if (delta <= 1e-9)
            return new HslColor(0.0, 0.0, l);

        var s = l > 0.5 ? delta / (2.0 - max - min) : delta / (max + min);
        double h;
        if (Math.Abs(max - r) <= 1e-9)
            h = ((g - b) / delta) + (g < b ? 6.0 : 0.0);
        else if (Math.Abs(max - g) <= 1e-9)
            h = ((b - r) / delta) + 2.0;
        else
            h = ((r - g) / delta) + 4.0;

        return new HslColor(NormalizeHue(h * 60.0), Math.Clamp(s, 0.0, 1.0), Math.Clamp(l, 0.0, 1.0));
    }

    public static RgbColor HslToRgb(double h, double s, double l)
    {
        h = NormalizeHue(h);
        s = Math.Clamp(s, 0.0, 1.0);
        l = Math.Clamp(l, 0.0, 1.0);

        if (s <= 1e-9)
        {
            var gray = (byte)Math.Round(l * 255.0);
            return new RgbColor(gray, gray, gray);
        }

        var q = l < 0.5 ? l * (1.0 + s) : l + s - l * s;
        var p = 2.0 * l - q;
        var hk = h / 360.0;

        static double HueToChannel(double p, double q, double t)
        {
            if (t < 0.0) t += 1.0;
            if (t > 1.0) t -= 1.0;
            if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
            if (t < 1.0 / 2.0) return q;
            if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
            return p;
        }

        var r = (byte)Math.Clamp(Math.Round(HueToChannel(p, q, hk + 1.0 / 3.0) * 255.0), 0, 255);
        var g = (byte)Math.Clamp(Math.Round(HueToChannel(p, q, hk) * 255.0), 0, 255);
        var b = (byte)Math.Clamp(Math.Round(HueToChannel(p, q, hk - 1.0 / 3.0) * 255.0), 0, 255);
        return new RgbColor(r, g, b);
    }

    public static double HueDistanceDegrees(double h1, double h2)
    {
        var diff = Math.Abs(NormalizeHue(h1) - NormalizeHue(h2));
        return Math.Min(diff, 360.0 - diff);
    }

    private static double NormalizeHue(double hue)
    {
        var normalized = hue % 360.0;
        return normalized < 0.0 ? normalized + 360.0 : normalized;
    }

    private static RgbColor FromHex(uint rgb) =>
        new((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
}
