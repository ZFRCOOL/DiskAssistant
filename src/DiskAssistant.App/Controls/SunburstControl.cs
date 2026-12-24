using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DiskAssistant.Core;

namespace DiskAssistant.App.Controls;

public sealed class SunburstControl : FrameworkElement
{
    private const int MaxRings = 3;
    private const double MinAngleDeg = 1.5;
    private const double RingGap = 1.5;
    private const double HoverExpandPx = 4.0;
    private const double AnimDurationMs = 180.0;

    private static readonly string[] TonalKeys = [];

    private sealed class ArcSegmentItem
    {
        public ScanNode? Node { get; init; }
        public ScanNode? TopAncestor { get; init; }
        public int Ring { get; init; }
        public int FamilyIndex { get; init; }
        public int SiblingIndex { get; init; }
        public string Name { get; init; } = "";
        public long Bytes { get; init; }
        public double RatioOfTotal { get; init; }
        public double StartAngleDeg { get; init; }
        public double SweepAngleDeg { get; init; }
        public bool IsSafeHighlight { get; init; }
        public bool IsAggregate { get; init; }
        public double InnerRadius { get; set; }
        public double OuterRadius { get; set; }
        public double ExpandProgress { get; set; }
        public double ExpandTarget { get; set; }
    }

    private readonly List<ArcSegmentItem> segments = [];
    private IReadOnlySet<ScanNode>? safeHighlights;
    private ScanNode? selectedNode;
    private ArcSegmentItem? hoveredSegment;
    private string centerTitle = "等待扫描";
    private long representedBytes;
    private bool canGoUp;
    private bool centerHovered;
    private Point centerPoint;
    private double innerHoleRadius;
    private bool animating;
    private long lastTick;

    public long RepresentedBytes => representedBytes;

    public event Action<ScanNode>? NodeSelected;
    public event Action<ScanNode>? NodeOpened;
    public event Action? CenterUpClicked;
    public event Action? SmallItemsSelected;

    public SunburstControl()
    {
        ClipToBounds = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => InvalidateVisual();
        MouseMove += OnMouseMove;
        MouseLeave += OnMouseLeave;
        MouseLeftButtonDown += OnMouseLeftButtonDown;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => ThemeManager.ThemeChanged += OnThemeChanged;

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        StopAnimation();
    }

    private void OnThemeChanged(bool _) => InvalidateVisual();

    public void SetNodes(
        IEnumerable<ScanNode> nodes,
        string title = "",
        bool allowGoUp = false,
        IReadOnlySet<ScanNode>? safeHighlightNodes = null)
    {
        safeHighlights = safeHighlightNodes;
        centerTitle = string.IsNullOrWhiteSpace(title) ? "当前目录" : title;
        canGoUp = allowGoUp;
        selectedNode = null;
        hoveredSegment = null;
        centerHovered = false;
        ToolTip = null;
        segments.Clear();

        var ordered = nodes.Where(n => n.Bytes > 0).OrderByDescending(n => n.Bytes).ToArray();
        representedBytes = ordered.Sum(n => n.Bytes);
        if (representedBytes > 0)
        {
            BuildRing(ordered, 0, -90d, 360d, representedBytes, familyIndex: -1, topAncestor: null, maxItems: 14);
        }

        UpdateAnimationTargets();
        InvalidateVisual();
    }

    public void SelectNode(ScanNode? node)
    {
        if (ReferenceEquals(selectedNode, node)) return;
        selectedNode = node;
        UpdateAnimationTargets();
        InvalidateVisual();
    }

    public ScanNode? HitTestNode(Point point)
    {
        var hit = HitTestSegment(point);
        return hit?.Node;
    }

    internal static bool IsSafeCleanNode(ScanNode? node, IReadOnlySet<ScanNode>? highlights, int ring = 0)
    {
        if (node == null) return false;
        if (highlights != null && highlights.Contains(node)) return true;
        // 嵌套子环（ring > 0）仅走纯路径规则，避免为上千个子扇区触发 Assessment / 目录内容扫描
        if (ring > 0) return FileAnalyzer.IsCleanableCachePath(node.Path);
        return node.Verdict is "可清理缓存" or "关闭 IDE 后可清理";
    }

    internal static Color GetTonalColor(int tonalIndex)
    {
        return ChartPalette.GetColor(Math.Max(0, tonalIndex));
    }

    private ScanNode? ResolveFocusedVisibleNode(ScanNode? target)
    {
        if (target == null || segments.Count == 0) return null;
        var cursor = target;
        while (cursor != null)
        {
            if (segments.Any(s => ReferenceEquals(s.Node, cursor)))
                return cursor;
            cursor = cursor.Parent;
        }
        return null;
    }

    private void BuildRing(
        IReadOnlyList<ScanNode> children,
        int ring,
        double startDeg,
        double spanDeg,
        long totalBytes,
        int familyIndex,
        ScanNode? topAncestor,
        int maxItems)
    {
        if (ring >= MaxRings || spanDeg < MinAngleDeg || children.Count == 0) return;

        var parentSum = children.Sum(c => c.Bytes);
        if (parentSum <= 0) return;

        double cursor = startDeg;
        var visible = new List<ScanNode>();
        var smallBytes = 0L;
        var smallCount = 0;

        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            var sweep = spanDeg * child.Bytes / parentSum;
            if (visible.Count < maxItems && (sweep >= MinAngleDeg || (ring == 0 && i < 3)))
                visible.Add(child);
            else
            {
                smallBytes += child.Bytes;
                smallCount++;
            }
        }

        for (var i = 0; i < visible.Count; i++)
        {
            var node = visible[i];
            var sweep = spanDeg * node.Bytes / parentSum;
            if (sweep <= 0.15) continue;

            var itemFamily = ring == 0 ? i : familyIndex;
            var siblingIdx = ring == 0 ? 0 : i;
            var top = ring == 0 ? node : topAncestor;
            var isSafe = IsSafeCleanNode(node, safeHighlights, ring);

            segments.Add(new ArcSegmentItem
            {
                Node = node,
                TopAncestor = top,
                Ring = ring,
                FamilyIndex = itemFamily,
                SiblingIndex = siblingIdx,
                Name = node.Name,
                Bytes = node.Bytes,
                RatioOfTotal = totalBytes > 0 ? node.Bytes * 100d / totalBytes : 0d,
                StartAngleDeg = cursor,
                SweepAngleDeg = sweep,
                IsSafeHighlight = isSafe,
                IsAggregate = false
            });

            if (ring + 1 < MaxRings && node.IsDirectory && node.LinkTarget == null && node.Children.Count > 0 && sweep >= 6d)
            {
                var subChildren = node.Children.Where(c => c.Bytes > 0).OrderByDescending(c => c.Bytes).ToArray();
                if (subChildren.Length > 0)
                {
                    var subSum = subChildren.Sum(c => c.Bytes);
                    var effectiveSpan = Math.Min(sweep, sweep * subSum / node.Bytes);
                    BuildRing(subChildren, ring + 1, cursor, effectiveSpan, totalBytes, itemFamily, top, maxItems: 10);
                }
            }

            cursor += sweep;
        }

        if (smallBytes > 0)
        {
            var sweep = Math.Max(0, (startDeg + spanDeg) - cursor);
            if (sweep >= 0.4)
            {
                segments.Add(new ArcSegmentItem
                {
                    Node = null,
                    TopAncestor = topAncestor,
                    Ring = ring,
                    FamilyIndex = ring == 0 ? -1 : familyIndex,
                    SiblingIndex = visible.Count,
                    Name = $"其他 {smallCount:N0} 项",
                    Bytes = smallBytes,
                    RatioOfTotal = totalBytes > 0 ? smallBytes * 100d / totalBytes : 0d,
                    StartAngleDeg = cursor,
                    SweepAngleDeg = sweep,
                    IsSafeHighlight = false,
                    IsAggregate = true
                });
            }
        }
    }

    private void UpdateAnimationTargets()
    {
        var focusedNode = ResolveFocusedVisibleNode(selectedNode);
        foreach (var seg in segments)
        {
            var isFocused = (seg.Node != null && ReferenceEquals(seg.Node, focusedNode)) || ReferenceEquals(seg, hoveredSegment);
            seg.ExpandTarget = isFocused ? 1d : 0d;
            if (ThemeManager.DisableAnimations)
                seg.ExpandProgress = seg.ExpandTarget;
        }

        if (ThemeManager.DisableAnimations)
        {
            StopAnimation();
            return;
        }

        var needsAnim = segments.Any(s => Math.Abs(s.ExpandTarget - s.ExpandProgress) > 0.005);
        if (needsAnim && !animating)
        {
            animating = true;
            lastTick = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnAnimationFrame;
        }
    }

    private void StopAnimation()
    {
        if (!animating) return;
        animating = false;
        CompositionTarget.Rendering -= OnAnimationFrame;
    }

    private void OnAnimationFrame(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsedMs = (now - lastTick) * 1000.0 / Stopwatch.Frequency;
        lastTick = now;
        var step = Math.Clamp(elapsedMs / AnimDurationMs, 0.01, 1.0);

        var anyActive = false;
        foreach (var seg in segments)
        {
            var diff = seg.ExpandTarget - seg.ExpandProgress;
            if (Math.Abs(diff) <= 0.005)
            {
                seg.ExpandProgress = seg.ExpandTarget;
            }
            else
            {
                seg.ExpandProgress += diff * Math.Min(1.0, step * 2.2);
                anyActive = true;
            }
        }

        InvalidateVisual();
        if (!anyActive) StopAnimation();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 10 || h <= 10) return;

        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        centerPoint = new Point(w / 2d, h / 2d);
        var maxRadius = Math.Max(20d, Math.Min(w, h) / 2d - 12d);
        innerHoleRadius = maxRadius * 0.36;

        var gapBrush = ThemeManager.GetBrush("CardBgBrush");
        var ringGapPen = new Pen(gapBrush, RingGap);
        ringGapPen.Freeze();

        if (segments.Count == 0 || representedBytes <= 0)
        {
            DrawEmptyRing(dc, centerPoint, innerHoleRadius, maxRadius);
            return;
        }

        var usedRings = segments.Max(s => s.Ring) + 1;
        var ringBand = (maxRadius - innerHoleRadius - (usedRings - 1) * RingGap) / usedRings;
        if (ringBand <= 4d) return;

        var accentColor = ThemeManager.GetColor("AccentPrimaryBrush");
        var safeColor = ThemeManager.GetColor("SafeFocalBrush");
        var innerContrastColor = ThemeManager.IsDark ? Color.FromArgb(220, 255, 255, 255) : Color.FromArgb(235, 255, 255, 255);
        var accentBorderPen = new Pen(ThemeManager.FrozenBrush(accentColor), 2.1);
        accentBorderPen.Freeze();
        var innerBorderPen = new Pen(ThemeManager.FrozenBrush(innerContrastColor), 3.6);
        innerBorderPen.Freeze();
        var focusedNode = ResolveFocusedVisibleNode(selectedNode);
        var focusedOverlays = new List<StreamGeometry>();

        foreach (var seg in segments)
        {
            var rIn = innerHoleRadius + seg.Ring * (ringBand + RingGap);
            var rOut = rIn + ringBand;

            var eased = EaseOutCubic(Math.Clamp(seg.ExpandProgress, 0d, 1d));
            var expand = HoverExpandPx * eased;
            seg.InnerRadius = rIn;
            seg.OuterRadius = rOut + expand;

            var isSelected = seg.Node != null && ReferenceEquals(seg.Node, focusedNode);
            var isHovered = ReferenceEquals(seg, hoveredSegment);
            var isFocused = isSelected || isHovered;

            Color fillColor;
            if (seg.IsSafeHighlight)
            {
                fillColor = safeColor;
                if (seg.Ring > 0)
                {
                    var hsl = ChartColorModel.RgbToHsl(new RgbColor(safeColor.R, safeColor.G, safeColor.B));
                    var lShift = (seg.SiblingIndex % 2 == 0 ? 0.045 : -0.045) + (ThemeManager.IsDark ? -0.04 * seg.Ring : 0.05 * seg.Ring);
                    var adjusted = ChartColorModel.HslToRgb(hsl.H, Math.Clamp(hsl.S - 0.04 * seg.Ring, 0.35, 0.90), Math.Clamp(hsl.L + lShift, 0.25, 0.78));
                    fillColor = Color.FromRgb(adjusted.R, adjusted.G, adjusted.B);
                }
            }
            else
            {
                fillColor = ChartPalette.GetColor(seg.FamilyIndex, seg.Ring, seg.SiblingIndex, seg.IsAggregate);
            }

            if (isFocused)
                fillColor = ChartPalette.BoostForFocus(fillColor);

            var fillBrush = ThemeManager.FrozenBrush(fillColor);
            var geom = CreateAnnulusSector(centerPoint, seg.InnerRadius, seg.OuterRadius, seg.StartAngleDeg, seg.SweepAngleDeg);
            dc.DrawGeometry(fillBrush, ringGapPen, geom);

            if (isFocused)
                focusedOverlays.Add(geom);
        }

        // 双层高对比焦点描边置于最上层，确保不被相邻扇区遮挡且保留原家族色系
        foreach (var geom in focusedOverlays)
        {
            dc.DrawGeometry(null, innerBorderPen, geom);
            dc.DrawGeometry(null, accentBorderPen, geom);
        }

        DrawCenterHub(dc, centerPoint, innerHoleRadius);
    }

    private void DrawEmptyRing(DrawingContext dc, Point center, double rIn, double rOut)
    {
        var trackWidth = Math.Max(14d, (rOut - rIn) * 0.42);
        var midRadius = rIn + (rOut - rIn) * 0.45;
        var trackPen = new Pen(ThemeManager.GetBrush("SubtleFillBrush"), trackWidth);
        trackPen.Freeze();
        dc.DrawEllipse(null, trackPen, center, midRadius, midRadius);

        DrawCenteredText(dc, "暂无分布", center.Y - 12, rIn * 2.1, 13.5, FontWeights.SemiBold, ThemeManager.GetBrush("InkSecondaryBrush"), false);
        DrawCenteredText(dc, "扫描或筛选后显示", center.Y + 8, rIn * 2.1, 11, FontWeights.Normal, ThemeManager.GetBrush("InkMutedBrush"), false);
    }

    private void DrawCenterHub(DrawingContext dc, Point center, double radius)
    {
        var hubFill = centerHovered && canGoUp
            ? ThemeManager.GetBrush("SubtleFillBrush")
            : ThemeManager.GetBrush("CardBgBrush");
        dc.DrawEllipse(hubFill, null, center, Math.Max(1, radius - 1.5), Math.Max(1, radius - 1.5));

        var maxWidth = Math.Max(40, radius * 1.72);
        if (hoveredSegment != null)
        {
            var sizeStr = Format.Bytes(hoveredSegment.Bytes);
            var pctStr = hoveredSegment.RatioOfTotal >= 0.1 ? $"{hoveredSegment.RatioOfTotal:F1}%" : "<0.1%";
            DrawCenteredText(dc, sizeStr, center.Y - 22, maxWidth, 16, FontWeights.SemiBold, ThemeManager.GetBrush("InkPrimaryBrush"), mono: true);
            DrawCenteredText(dc, hoveredSegment.Name, center.Y + 1, maxWidth, 11, FontWeights.Medium, ThemeManager.GetBrush("InkSecondaryBrush"), mono: false);
            var hintBrush = hoveredSegment.IsSafeHighlight ? ThemeManager.GetBrush("SafeTextBrush") : ThemeManager.GetBrush("AccentPrimaryBrush");
            var hintText = hoveredSegment.IsSafeHighlight ? $"{pctStr} · 可清理" : pctStr;
            DrawCenteredText(dc, hintText, center.Y + 17, maxWidth, 10.5, FontWeights.Medium, hintBrush, mono: true);
        }
        else
        {
            var sizeStr = Format.Bytes(representedBytes);
            DrawCenteredText(dc, sizeStr, center.Y - (canGoUp ? 21 : 14), maxWidth, 17, FontWeights.SemiBold, ThemeManager.GetBrush("InkPrimaryBrush"), mono: true);
            DrawCenteredText(dc, centerTitle, center.Y + (canGoUp ? 2 : 9), maxWidth, 11, FontWeights.Normal, ThemeManager.GetBrush("InkMutedBrush"), mono: false);
            if (canGoUp)
                DrawCenteredText(dc, "↑ 点击返回", center.Y + 19, maxWidth, 10, FontWeights.Medium, ThemeManager.GetBrush("AccentPrimaryBrush"), mono: false);
        }
    }

    private void DrawCenteredText(DrawingContext dc, string text, double topY, double maxWidth, double fontSize, FontWeight weight, Brush brush, bool mono)
    {
        var family = mono ? "Cascadia Mono, Consolas, Segoe UI" : "Inter, Segoe UI, Microsoft YaHei UI";
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily(family), FontStyles.Normal, weight, FontStretches.Normal),
            fontSize,
            brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = maxWidth,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center
        };
        dc.DrawText(ft, new Point(centerPoint.X - maxWidth / 2d, topY));
    }

    private static StreamGeometry CreateAnnulusSector(Point center, double rIn, double rOut, double startDeg, double sweepDeg)
    {
        var geom = new StreamGeometry();
        using var ctx = geom.Open();

        var clampedSweep = Math.Clamp(sweepDeg, 0.01, 359.98);
        var startRad = DegToRad(startDeg);
        var midRad = DegToRad(startDeg + clampedSweep / 2d);
        var endRad = DegToRad(startDeg + clampedSweep);

        var pOutStart = Polar(center, rOut, startRad);
        var pOutEnd = Polar(center, rOut, endRad);
        var pInEnd = Polar(center, rIn, endRad);
        var pInStart = Polar(center, rIn, startRad);

        ctx.BeginFigure(pOutStart, isFilled: true, isClosed: true);
        if (clampedSweep >= 359.9)
        {
            var pOutMid = Polar(center, rOut, midRad);
            var pInMid = Polar(center, rIn, midRad);
            ctx.ArcTo(pOutMid, new Size(rOut, rOut), 0, false, SweepDirection.Clockwise, true, false);
            ctx.ArcTo(pOutEnd, new Size(rOut, rOut), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(pInEnd, true, false);
            ctx.ArcTo(pInMid, new Size(rIn, rIn), 0, false, SweepDirection.Counterclockwise, true, false);
            ctx.ArcTo(pInStart, new Size(rIn, rIn), 0, false, SweepDirection.Counterclockwise, true, false);
        }
        else
        {
            var isLarge = clampedSweep > 180d;
            ctx.ArcTo(pOutEnd, new Size(rOut, rOut), 0, isLarge, SweepDirection.Clockwise, true, false);
            ctx.LineTo(pInEnd, true, false);
            ctx.ArcTo(pInStart, new Size(rIn, rIn), 0, isLarge, SweepDirection.Counterclockwise, true, false);
        }

        geom.Freeze();
        return geom;
    }

    private ArcSegmentItem? HitTestSegment(Point pt)
    {
        if (segments.Count == 0) return null;
        var dx = pt.X - centerPoint.X;
        var dy = pt.Y - centerPoint.Y;
        var dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < innerHoleRadius) return null;

        var angle = Math.Atan2(dy, dx) * 180d / Math.PI;
        if (angle < -90d) angle += 360d;

        foreach (var seg in segments)
        {
            if (dist < seg.InnerRadius || dist > seg.OuterRadius + 1.0) continue;
            var end = seg.StartAngleDeg + seg.SweepAngleDeg;
            if (angle >= seg.StartAngleDeg && angle <= end)
                return seg;
            if (angle + 360d >= seg.StartAngleDeg && angle + 360d <= end)
                return seg;
        }
        return null;
    }

    private bool IsInsideCenter(Point pt)
    {
        if (segments.Count == 0) return false;
        var dx = pt.X - centerPoint.X;
        var dy = pt.Y - centerPoint.Y;
        return dx * dx + dy * dy <= innerHoleRadius * innerHoleRadius;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        var hit = HitTestSegment(pos);
        var inCenter = canGoUp && IsInsideCenter(pos);

        if (!ReferenceEquals(hit, hoveredSegment) || inCenter != centerHovered)
        {
            hoveredSegment = hit;
            centerHovered = inCenter;
            UpdateAnimationTargets();
            InvalidateVisual();

            if (hit != null)
            {
                ToolTip = hit.Node == null
                    ? $"{hit.Name} · {Format.Bytes(hit.Bytes)}（占 {hit.RatioOfTotal:F1}%）\n点击在右侧列表查看全部项目"
                    : $"{hit.Node.Name} · {Format.Bytes(hit.Bytes)}（占 {hit.RatioOfTotal:F1}%）\n{hit.Node.Purpose}\n建议：{hit.Node.Verdict}";
            }
            else if (inCenter)
            {
                ToolTip = "点击返回上一级目录";
            }
            else
            {
                ToolTip = null;
            }
        }

        Cursor = hit != null || inCenter ? Cursors.Hand : Cursors.Arrow;
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (hoveredSegment != null || centerHovered)
        {
            hoveredSegment = null;
            centerHovered = false;
            ToolTip = null;
            UpdateAnimationTargets();
            InvalidateVisual();
        }
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (canGoUp && IsInsideCenter(pos))
        {
            CenterUpClicked?.Invoke();
            e.Handled = true;
            return;
        }

        var hit = HitTestSegment(pos);
        if (hit == null) return;
        if (hit.Node == null)
        {
            SmallItemsSelected?.Invoke();
            e.Handled = true;
            return;
        }

        SelectNode(hit.Node);
        NodeSelected?.Invoke(hit.Node);
        if (e.ClickCount == 2 && hit.Node.IsDirectory && hit.Node.LinkTarget == null)
            NodeOpened?.Invoke(hit.Node);
        e.Handled = true;
    }

    private static double DegToRad(double deg) => deg * Math.PI / 180d;
    private static Point Polar(Point center, double r, double rad) => new(center.X + r * Math.Cos(rad), center.Y + r * Math.Sin(rad));
    private static double EaseOutCubic(double t) => 1d - Math.Pow(1d - t, 3d);
}
