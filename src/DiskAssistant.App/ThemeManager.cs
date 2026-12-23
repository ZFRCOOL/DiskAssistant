using System.Windows;
using System.Windows.Media;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public static class ThemeManager
{
    public const string LightThemeName = "Light";
    public const string DarkThemeName = "Dark";

    private static readonly Uri LightUri = new("Themes/LightTheme.xaml", UriKind.Relative);
    private static readonly Uri DarkUri = new("Themes/DarkTheme.xaml", UriKind.Relative);

    public static bool IsSmokeMode { get; private set; }
    public static bool DisableAnimations => IsSmokeMode;
    public static string CurrentTheme { get; private set; } = LightThemeName;
    public static bool IsDark => string.Equals(CurrentTheme, DarkThemeName, StringComparison.OrdinalIgnoreCase);

    public static event Action<bool>? ThemeChanged;

    public static void Initialize()
    {
        var args = Environment.GetCommandLineArgs();
        IsSmokeMode = args.Contains("--smoke");

        var initialTheme = LightThemeName;
        if (!IsSmokeMode)
        {
            var saved = AppSettings.Load().Theme;
            if (string.Equals(saved, DarkThemeName, StringComparison.OrdinalIgnoreCase))
                initialTheme = DarkThemeName;
        }

        ApplyTheme(initialTheme, persist: false);
    }

    public static void ApplyTheme(string? theme, bool persist = false)
    {
        var normalized = string.Equals(theme, DarkThemeName, StringComparison.OrdinalIgnoreCase)
            ? DarkThemeName
            : LightThemeName;
        var uri = normalized == DarkThemeName ? DarkUri : LightUri;

        if (Application.Current is { } app)
        {
            var dict = new ResourceDictionary { Source = uri };
            var merged = app.Resources.MergedDictionaries;
            if (merged.Count > 0)
                merged[0] = dict;
            else
                merged.Add(dict);
        }

        var changed = !string.Equals(CurrentTheme, normalized, StringComparison.Ordinal);
        CurrentTheme = normalized;

        if (persist && !IsSmokeMode)
        {
            try
            {
                var latest = AppSettings.Load();
                AppSettings.Save(latest with { Theme = normalized });
            }
            catch
            {
                // 避免主题切换因磁盘权限/占用导致 UI 中断
            }
        }

        if (changed)
            ThemeChanged?.Invoke(IsDark);
    }

    public static SolidColorBrush GetBrush(string key)
    {
        if (Application.Current?.TryFindResource(key) is SolidColorBrush brush)
            return brush;
        return Brushes.Transparent;
    }

    public static Color GetColor(string key)
    {
        if (Application.Current?.TryFindResource(key) is SolidColorBrush brush)
            return brush.Color;
        return Colors.Transparent;
    }

    public static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
