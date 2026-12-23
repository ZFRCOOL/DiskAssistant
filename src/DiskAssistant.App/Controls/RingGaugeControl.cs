using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace DiskAssistant.App.Controls;

public sealed class RingGaugeControl : FrameworkElement
{
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(RingGaugeControl),
        new FrameworkPropertyMetadata(0d, OnProgressChanged));

    public static readonly DependencyProperty IsScanningProperty = DependencyProperty.Register(
        nameof(IsScanning), typeof(bool), typeof(RingGaugeControl),
        new FrameworkPropertyMetadata(false, OnScanningChanged));

    public static readonly DependencyProperty CenterTextProperty = DependencyProperty.Register(
        nameof(CenterText), typeof(string), typeof(RingGaugeControl),
        new FrameworkPropertyMetadata("待检", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(RingGaugeControl),
        new FrameworkPropertyMetadata(8d, FrameworkPropertyMetadataOptions.AffectsRender));

    private double displayProgress;
    private double scanAngle;
    private bool animating;
    private long lastTick;

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public bool IsScanning
    {
        get => (bool)GetValue(IsScanningProperty);
        set => SetValue(IsScanningProperty, value);
    }

    public string CenterText
    {
        get => (string)GetValue(CenterTextProperty);
        set => SetValue(CenterTextProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public RingGaugeControl()
    {
        Loaded += (_, _) => ThemeManager.ThemeChanged += OnThemeChanged;
        Unloaded += (_, _) =>
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            StopAnimation();
        };
    }

    private void OnThemeChanged(bool _) => InvalidateVisual();

    private static void OnProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var gauge = (RingGaugeControl)d;
        var target = Math.Clamp((double)e.NewValue, 0d, 1d);
        if (ThemeManager.DisableAnimations)
        {
            gauge.displayProgress = target;
            gauge.InvalidateVisual();
            return;
        }
        gauge.StartAnimation();
    }

    private static void OnScanningChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var gauge = (RingGaugeControl)d;
        if ((bool)e.NewValue && !ThemeManager.DisableAnimations)
            gauge.StartAnimation();
        else
            gauge.InvalidateVisual();
    }

    private void StartAnimation()
    {
        if (animating) return;
        animating = true;
        lastTick = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnFrame;
    }

    private void StopAnimation()
    {
        if (!animating) return;
        animating = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp((now - lastTick) / (double)Stopwatch.Frequency, 0.001, 0.1);
        lastTick = now;

        var target = Math.Clamp(Progress, 0d, 1d);
        var diff = target - displayProgress;
        var stillActive = false;

        if (Math.Abs(diff) > 0.004)
        {
            displayProgress += diff * Math.Min(1.0, dt * 11.0);
            stillActive = true;
        }
        else
        {
            displayProgress = target;
        }

        if (IsScanning && !ThemeManager.DisableAnimations)
        {
            scanAngle = (scanAngle + dt * 260d) % 360d;
            stillActive = true;
        }

        InvalidateVisual();
        if (!stillActive) StopAnimation();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 16) return;

        var center = new Point(ActualWidth / 2d, ActualHeight / 2d);
        var thickness = Math.Max(3d, StrokeThickness);
        var radius = (size - thickness) / 2d - 2d;
        if (radius <= 4d) return;

        var trackPen = new Pen(ThemeManager.GetBrush("SubtleFillBrush"), thickness);
        trackPen.Freeze();
        dc.DrawEllipse(null, trackPen, center, radius, radius);

        var arcPen = new Pen(ThemeManager.GetBrush("SafeFocalBrush"), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        arcPen.Freeze();

        if (IsScanning)
        {
            dc.DrawGeometry(null, arcPen, CreateArc(center, radius, -90d + scanAngle, 105d));
        }
        else if (displayProgress > 0.005)
        {
            dc.DrawGeometry(null, arcPen, CreateArc(center, radius, -90d, Math.Min(359.5d, displayProgress * 360d)));
        }

        if (!string.IsNullOrWhiteSpace(CenterText))
        {
            var ft = new FormattedText(
                CenterText,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Cascadia Mono, Consolas, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                Math.Max(11, size * 0.19),
                IsScanning ? ThemeManager.GetBrush("SafeTextBrush") : ThemeManager.GetBrush("InkPrimaryBrush"),
                VisualTreeHelper.GetDpi(this).PixelsPerDip)
            {
                MaxTextWidth = radius * 1.65,
                TextAlignment = TextAlignment.Center,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            dc.DrawText(ft, new Point(center.X - ft.MaxTextWidth / 2d, center.Y - ft.Height / 2d));
        }
    }

    private static StreamGeometry CreateArc(Point center, double radius, double startDeg, double sweepDeg)
    {
        var geom = new StreamGeometry();
        using var ctx = geom.Open();

        var startRad = startDeg * Math.PI / 180d;
        var endRad = (startDeg + sweepDeg) * Math.PI / 180d;
        var pStart = new Point(center.X + radius * Math.Cos(startRad), center.Y + radius * Math.Sin(startRad));
        var pEnd = new Point(center.X + radius * Math.Cos(endRad), center.Y + radius * Math.Sin(endRad));

        ctx.BeginFigure(pStart, isFilled: false, isClosed: false);
        ctx.ArcTo(pEnd, new Size(radius, radius), 0, sweepDeg > 180d, SweepDirection.Clockwise, true, false);
        geom.Freeze();
        return geom;
    }
}
