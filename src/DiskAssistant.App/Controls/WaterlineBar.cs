using System.Windows;
using System.Windows.Media;

namespace DiskAssistant.App.Controls;

public sealed class WaterlineBar : FrameworkElement
{
    public static readonly DependencyProperty UsedRatioProperty = DependencyProperty.Register(
        nameof(UsedRatio), typeof(double), typeof(WaterlineBar),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ReclaimableRatioProperty = DependencyProperty.Register(
        nameof(ReclaimableRatio), typeof(double), typeof(WaterlineBar),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WarningLevelProperty = DependencyProperty.Register(
        nameof(WarningLevel), typeof(int), typeof(WaterlineBar),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForceSafeBarProperty = DependencyProperty.Register(
        nameof(ForceSafeBar), typeof(bool), typeof(WaterlineBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public double UsedRatio
    {
        get => (double)GetValue(UsedRatioProperty);
        set => SetValue(UsedRatioProperty, value);
    }

    public double ReclaimableRatio
    {
        get => (double)GetValue(ReclaimableRatioProperty);
        set => SetValue(ReclaimableRatioProperty, value);
    }

    public int WarningLevel
    {
        get => (int)GetValue(WarningLevelProperty);
        set => SetValue(WarningLevelProperty, value);
    }

    public bool ForceSafeBar
    {
        get => (bool)GetValue(ForceSafeBarProperty);
        set => SetValue(ForceSafeBarProperty, value);
    }

    public WaterlineBar()
    {
        Height = 4;
        SnapsToDevicePixels = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => ThemeManager.ThemeChanged += OnThemeChanged;
    private void OnUnloaded(object sender, RoutedEventArgs e) => ThemeManager.ThemeChanged -= OnThemeChanged;
    private void OnThemeChanged(bool _) => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        var radius = h / 2d;
        dc.DrawRoundedRectangle(ThemeManager.GetBrush("SubtleFillBrush"), null, new Rect(0, 0, w, h), radius, radius);

        var used = Math.Clamp(UsedRatio, 0d, 1d);
        var reclaim = Math.Clamp(ReclaimableRatio, 0d, used);
        if (used <= 0) return;

        var usedWidth = used * w;
        var reclaimWidth = 0d;
        if (reclaim > 0)
        {
            reclaimWidth = Math.Min(usedWidth, Math.Max(4d, reclaim * w));
        }

        const double gap = 1.5;
        var solidWidth = reclaimWidth > 0 ? Math.Max(0d, usedWidth - reclaimWidth - gap) : usedWidth;

        var baseBrush = ForceSafeBar
            ? ThemeManager.GetBrush("SafeFocalBrush")
            : WarningLevel switch
            {
                >= 2 => ThemeManager.GetBrush("DangerFocalBrush"),
                1 => ThemeManager.GetBrush("WarnFocalBrush"),
                _ => ThemeManager.GetBrush("ChartTonal1")
            };

        if (solidWidth >= 1d)
            dc.DrawRoundedRectangle(baseBrush, null, new Rect(0, 0, solidWidth, h), radius, radius);

        if (reclaimWidth >= 1d)
        {
            var rx = Math.Max(0d, usedWidth - reclaimWidth);
            dc.DrawRoundedRectangle(ThemeManager.GetBrush("SafeFocalBrush"), null, new Rect(rx, 0, reclaimWidth, h), radius, radius);
        }
    }
}
