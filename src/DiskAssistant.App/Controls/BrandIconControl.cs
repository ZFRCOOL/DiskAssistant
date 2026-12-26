using System.Windows;
using System.Windows.Media;

namespace DiskAssistant.App.Controls;

/// <summary>
/// 磁盘助手（方案 A · 稳重平衡版）原生矢量品牌图标控件。
/// 在任意 DPI 与尺寸下保持锐利渲染，与 Assets/DiskAssistant.ico 保持完全一致的视觉体系。
/// </summary>
public sealed class BrandIconControl : FrameworkElement
{
    private const double BaseSize = 256.0;

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(double), typeof(BrandIconControl),
        new FrameworkPropertyMetadata(10.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    private static readonly LinearGradientBrush BgBrush = CreateBgBrush();
    private static readonly RadialGradientBrush TopGlowBrush = CreateTopGlowBrush();
    private static readonly Pen InnerHighlightPen = CreateInnerHighlightPen();
    private static readonly LinearGradientBrush WhiteDiskBrush = CreateWhiteDiskBrush();
    private static readonly SolidColorBrush LeftArcBrush = CreateFrozenBrush(Color.FromArgb(0xEB, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BottomArcBrush = CreateFrozenBrush(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF));
    private static readonly LinearGradientBrush TealSliceBrush = CreateTealSliceBrush();

    private static readonly Geometry InnerRingGeometry = CreateInnerRing();
    private static readonly Geometry LeftArcGeometry = CreateLeftArc();
    private static readonly Geometry BottomArcGeometry = CreateBottomArc();
    private static readonly Geometry TealSliceGeometry = CreateTealSlice();

    public BrandIconControl()
    {
        SnapsToDevicePixels = false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0)
            return;

        double scaleX = w / BaseSize;
        double scaleY = h / BaseSize;
        double minDim = Math.Min(w, h);
        double logicalRadius = Math.Clamp(CornerRadius * (BaseSize / minDim), 0, BaseSize * 0.5);

        dc.PushTransform(new ScaleTransform(scaleX, scaleY));

        var baseRect = new Rect(0, 0, BaseSize, BaseSize);
        dc.DrawRoundedRectangle(BgBrush, null, baseRect, logicalRadius, logicalRadius);

        var sheenClip = new RectangleGeometry(baseRect, logicalRadius, logicalRadius);
        sheenClip.Freeze();
        dc.PushClip(sheenClip);
        dc.DrawRectangle(TopGlowBrush, null, baseRect);
        dc.Pop();

        const double strokeW = 4.0;
        var hlRect = new Rect(strokeW * 0.85, strokeW * 0.85, BaseSize - strokeW * 1.7, BaseSize - strokeW * 1.7);
        double hlRadius = Math.Max(0, logicalRadius - strokeW * 0.85);
        dc.DrawRoundedRectangle(null, InnerHighlightPen, hlRect, hlRadius, hlRadius);

        dc.DrawGeometry(WhiteDiskBrush, null, InnerRingGeometry);
        dc.DrawGeometry(LeftArcBrush, null, LeftArcGeometry);
        dc.DrawGeometry(BottomArcBrush, null, BottomArcGeometry);
        dc.DrawGeometry(TealSliceBrush, null, TealSliceGeometry);

        dc.Pop();
    }

    private static Geometry CreateInnerRing()
    {
        const double ringScale = 0.96;
        const double ox = 128.0 - 3.5;
        const double oy = 128.0 + 3.5;
        var outer = new EllipseGeometry(new Point(ox, oy), 48.0 * ringScale, 48.0 * ringScale);
        var inner = new EllipseGeometry(new Point(ox, oy), 23.0 * ringScale, 23.0 * ringScale);
        var combined = new CombinedGeometry(GeometryCombineMode.Exclude, outer, inner);
        combined.Freeze();
        return combined;
    }

    private static Geometry CreateLeftArc()
    {
        const double ringScale = 0.96;
        return CreateAnnularSector(124.5, 131.5, 57.0 * ringScale, 80.0 * ringScale, 136, 254);
    }

    private static Geometry CreateBottomArc()
    {
        const double ringScale = 0.96;
        return CreateAnnularSector(124.5, 131.5, 57.0 * ringScale, 80.0 * ringScale, 12, 120);
    }

    private static Geometry CreateTealSlice()
    {
        const double ringScale = 0.96;
        double popAngleRad = -47.0 * Math.PI / 180.0;
        double popDist = 8.0 * ringScale;
        double dx = Math.Cos(popAngleRad) * popDist;
        double dy = Math.Sin(popAngleRad) * popDist;
        return CreateAnnularSector(124.5 + dx, 131.5 + dy, 55.0 * ringScale, 84.0 * ringScale, -88, -6);
    }

    private static Geometry CreateAnnularSector(double cx, double cy, double rIn, double rOut, double startDeg, double endDeg)
    {
        double sweep = endDeg - startDeg;
        double sRad = startDeg * Math.PI / 180.0;
        double eRad = endDeg * Math.PI / 180.0;
        bool isLargeArc = sweep > 180.0;

        var pOuterStart = new Point(cx + rOut * Math.Cos(sRad), cy + rOut * Math.Sin(sRad));
        var pOuterEnd = new Point(cx + rOut * Math.Cos(eRad), cy + rOut * Math.Sin(eRad));
        var pInnerEnd = new Point(cx + rIn * Math.Cos(eRad), cy + rIn * Math.Sin(eRad));
        var pInnerStart = new Point(cx + rIn * Math.Cos(sRad), cy + rIn * Math.Sin(sRad));

        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(pOuterStart, isFilled: true, isClosed: true);
            ctx.ArcTo(pOuterEnd, new Size(rOut, rOut), 0, isLargeArc, SweepDirection.Clockwise, true, false);
            ctx.LineTo(pInnerEnd, true, false);
            ctx.ArcTo(pInnerStart, new Size(rIn, rIn), 0, isLargeArc, SweepDirection.Counterclockwise, true, false);
        }
        geom.Freeze();
        return geom;
    }

    private static LinearGradientBrush CreateBgBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x4A, 0x6C, 0xF0), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x3B, 0x5B, 0xDB), 0.48));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x28, 0x42, 0xB4), 1.0));
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush CreateTopGlowBrush()
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.32, 0.14),
            GradientOrigin = new Point(0.32, 0.14),
            RadiusX = 0.72,
            RadiusY = 0.58
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0));
        brush.Freeze();
        return brush;
    }

    private static Pen CreateInnerHighlightPen()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF), 0.55));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x08, 0xFF, 0xFF, 0xFF), 1.0));
        brush.Freeze();

        var pen = new Pen(brush, 4.0);
        pen.Freeze();
        return pen;
    }

    private static LinearGradientBrush CreateWhiteDiskBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.2, 0.0),
            EndPoint = new Point(0.8, 1.0)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0xFF, 0xFF), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xE6, 0xEC, 0xFF), 1.0));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateTealSliceBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.0, 0.0),
            EndPoint = new Point(1.0, 1.0)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x5E, 0xEA, 0xD4), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x14, 0xB8, 0xA6), 1.0));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
