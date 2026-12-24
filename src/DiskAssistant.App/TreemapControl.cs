using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DiskAssistant.App.Controls;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public sealed class TreemapControl : FrameworkElement
{
    private const double MinNestedBoxWidth = 78.0;
    private const double MinNestedBoxHeight = 56.0;
    private const double NestedHeaderHeight = 22.0;
    private const double MinChildPixelArea = 130.0;
    private const int MaxNestedChildren = 24;

    private sealed record OuterTile(
        ScanNode? Node,
        long Bytes,
        string Name,
        int FamilyIndex,
        bool IsSafeHighlight,
        int GroupCount = 0);

    private sealed record RenderedCell(
        Rect Bounds,
        ScanNode? Node,
        ScanNode? ParentNode,
        string Name,
        long Bytes,
        int FamilyIndex,
        int Depth,
        int SiblingIndex,
        bool IsSafeHighlight,
        bool IsHeader,
        bool IsAggregate);

    private sealed record SubItem(ScanNode? Node, long Bytes, string Name, bool IsSafeHighlight, bool IsAggregate);

    private IReadOnlyList<OuterTile> tiles = [];
    private IReadOnlySet<ScanNode>? safeHighlights;
    private readonly List<RenderedCell> hitCells = [];
    private ScanNode? selected;
    private ScanNode? hovered;
    private RenderedCell? hoveredCell;

    public event Action<ScanNode>? NodeSelected;
    public event Action<ScanNode>? NodeOpened;
    public event Action? SmallItemsSelected;

    public int VisibleTileCount => tiles.Count;
    public long RepresentedBytes => tiles.Sum(t => t.Bytes);

    public TreemapControl()
    {
        ClipToBounds = true;
        Loaded += (_, _) => ThemeManager.ThemeChanged += OnThemeChanged;
        Unloaded += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
        MouseLeftButtonDown += OnClick;
        MouseMove += OnHover;
        MouseLeave += OnLeave;
        SizeChanged += (_, _) => InvalidateVisual();
    }

    private void OnThemeChanged(bool _) => InvalidateVisual();

    public void SetNodes(IEnumerable<ScanNode> nodes, IReadOnlySet<ScanNode>? safeHighlightNodes = null)
    {
        safeHighlights = safeHighlightNodes;
        var ordered = nodes.Where(n => n.Bytes > 0).OrderByDescending(n => n.Bytes).ToArray();
        var total = ordered.Sum(n => n.Bytes);
        var visible = ordered.Take(400).TakeWhile((n, index) => index < 12 || n.Bytes >= total * 0.001).ToArray();
        var list = visible
            .Select((n, i) => new OuterTile(n, n.Bytes, n.Name, i, SunburstControl.IsSafeCleanNode(n, safeHighlightNodes)))
            .ToList();

        if (visible.Length < ordered.Length)
        {
            var remaining = ordered.Skip(visible.Length).ToArray();
            list.Add(new(null, remaining.Sum(n => n.Bytes), $"其他 {remaining.Length:N0} 项", -1, false, remaining.Length));
        }

        tiles = list;
        selected = null;
        hovered = null;
        hoveredCell = null;
        hitCells.Clear();
        ToolTip = null;
        InvalidateVisual();
    }

    public void SelectNode(ScanNode? node)
    {
        if (ReferenceEquals(selected, node)) return;
        selected = node;
        InvalidateVisual();
    }

    public ScanNode? HitTestNode(Point point)
    {
        var cell = Hit(point);
        return cell?.Node ?? cell?.ParentNode;
    }

    private ScanNode? ResolveFocusedVisibleNode(ScanNode? target)
    {
        if (target == null || hitCells.Count == 0) return null;
        var cursor = target;
        while (cursor != null)
        {
            if (hitCells.Any(c => ReferenceEquals(c.Node, cursor)))
                return cursor;
            cursor = cursor.Parent;
        }
        return null;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        hitCells.Clear();

        var rectangles = TreemapLayout.Arrange(tiles.Select(t => t.Bytes).ToArray(), ActualWidth, ActualHeight);
        if (rectangles.Count == 0)
        {
            var msg = "暂无可展示的空间分布\n扫描或切换筛选条件后查看";
            DrawText(drawing, msg, new Rect(16, Math.Max(10, ActualHeight / 2 - 24), Math.Max(1, ActualWidth - 32), 60),
                12.5, ThemeManager.GetBrush("InkMutedBrush"), centered: true);
            return;
        }

        var safeColor = ThemeManager.GetColor("SafeFocalBrush");
        var surfaceColor = ThemeManager.GetColor("CardBgBrush");
        var pendingFocusRects = new List<(Rect Bounds, double Radius)>();
        var pendingDraws = new List<Action<ScanNode?>>();

        foreach (var area in rectangles)
        {
            var tile = tiles[area.Index];
            var box = new Rect(area.X + 1.5, area.Y + 1.5, Math.Max(0, area.Width - 3), Math.Max(0, area.Height - 3));
            if (box.Width <= 0.5 || box.Height <= 0.5) continue;

            var canNest = tile.Node is { IsDirectory: true, LinkTarget: null } dirNode &&
                          dirNode.Children.Any(c => c.Bytes > 0) &&
                          box.Width >= MinNestedBoxWidth &&
                          box.Height >= MinNestedBoxHeight;

            if (canNest && tile.Node is { } dir)
            {
                var headerRect = new Rect(box.X, box.Y, box.Width, NestedHeaderHeight);
                var innerBox = new Rect(box.X + 3, box.Y + NestedHeaderHeight, Math.Max(0, box.Width - 6), Math.Max(0, box.Height - NestedHeaderHeight - 3));

                var subChildren = dir.Children.Where(c => c.Bytes > 0).OrderByDescending(c => c.Bytes).ToArray();
                var subTotal = subChildren.Sum(c => c.Bytes);
                var innerArea = innerBox.Width * innerBox.Height;

                var subItems = new List<SubItem>();
                long aggBytes = 0;
                int aggCount = 0;
                for (var i = 0; i < subChildren.Length; i++)
                {
                    var child = subChildren[i];
                    var estArea = subTotal > 0 ? innerArea * (child.Bytes / (double)subTotal) : 0;
                    if (subItems.Count < MaxNestedChildren && (estArea >= MinChildPixelArea || i < 2))
                        subItems.Add(new(child, child.Bytes, child.Name, SunburstControl.IsSafeCleanNode(child, safeHighlights, ring: 1), IsAggregate: false));
                    else
                    {
                        aggBytes += child.Bytes;
                        aggCount++;
                    }
                }
                if (aggBytes > 0)
                    subItems.Add(new(null, aggBytes, $"其他 {aggCount:N0} 项", false, IsAggregate: true));

                var subRects = TreemapLayout.Arrange(subItems.Select(s => s.Bytes).ToArray(), innerBox.Width, innerBox.Height);

                // 记录父标题/外框命中区（低优先级）
                hitCells.Add(new(headerRect, dir, dir.Parent, tile.Name, tile.Bytes, tile.FamilyIndex, 0, 0, tile.IsSafeHighlight, IsHeader: true, IsAggregate: false));

                var childCells = new List<RenderedCell>(subRects.Count);
                foreach (var sr in subRects)
                {
                    var sub = subItems[sr.Index];
                    var subBox = new Rect(innerBox.X + sr.X + 1.0, innerBox.Y + sr.Y + 1.0, Math.Max(0, sr.Width - 2.0), Math.Max(0, sr.Height - 2.0));
                    if (subBox.Width <= 0.5 || subBox.Height <= 0.5) continue;
                    var cell = new RenderedCell(subBox, sub.Node, dir, sub.Name, sub.Bytes, tile.FamilyIndex, 1, sr.Index, sub.IsSafeHighlight, IsHeader: false, IsAggregate: sub.IsAggregate);
                    childCells.Add(cell);
                    hitCells.Add(cell);
                }

                // 外框底命中兜底（点击 3px 内边距时也归属父目录）
                hitCells.Add(new(box, dir, dir.Parent, tile.Name, tile.Bytes, tile.FamilyIndex, 0, 0, tile.IsSafeHighlight, IsHeader: true, IsAggregate: false));

                pendingDraws.Add(focusedNode =>
                {
                    var baseOuter = tile.IsSafeHighlight
                        ? safeColor
                        : ChartPalette.GetColor(tile.FamilyIndex, 0, 0);
                    var isOuterFocused = ReferenceEquals(dir, focusedNode) || (ReferenceEquals(dir, hovered) && hoveredCell?.IsHeader == true);
                    if (isOuterFocused)
                        baseOuter = ChartPalette.BoostForFocus(baseOuter);

                    var containerBg = ChartPalette.Mix(baseOuter, surfaceColor, ThemeManager.IsDark ? 0.58 : 0.72);
                    var outerBorder = ThemeManager.FrozenBrush(baseOuter);
                    var outerPen = new Pen(outerBorder, 1.0);
                    outerPen.Freeze();

                    // 外框底色与顶栏
                    drawing.DrawRoundedRectangle(ThemeManager.FrozenBrush(containerBg), outerPen, box, 6, 6);
                    var headerClip = new RectangleGeometry(new Rect(box.X, box.Y, box.Width, NestedHeaderHeight));
                    drawing.PushClip(headerClip);
                    drawing.DrawRoundedRectangle(ThemeManager.FrozenBrush(baseOuter), null, new Rect(box.X, box.Y, box.Width, NestedHeaderHeight + 6), 6, 6);
                    drawing.Pop();

                    var headerTextBrush = ChartPalette.GetContrastTextBrush(baseOuter);
                    var headerTitle = $"{tile.Name} · {Format.Bytes(tile.Bytes)}";
                    DrawSingleLineText(drawing, headerTitle, new Rect(box.X + 8, box.Y + 3, Math.Max(1, box.Width - 16), NestedHeaderHeight - 4), 10.5, FontWeights.SemiBold, headerTextBrush);

                    if (isOuterFocused)
                        pendingFocusRects.Add((box, 6));

                    foreach (var cell in childCells)
                    {
                        var subColor = cell.IsSafeHighlight
                            ? AdjustSafeSubColor(safeColor, cell.SiblingIndex)
                            : ChartPalette.GetColor(cell.FamilyIndex, 1, cell.SiblingIndex, cell.IsAggregate);

                        var isSubFocused = (cell.Node != null && ReferenceEquals(cell.Node, focusedNode)) || ReferenceEquals(cell, hoveredCell);
                        if (isSubFocused)
                            subColor = ChartPalette.BoostForFocus(subColor);

                        drawing.DrawRoundedRectangle(ThemeManager.FrozenBrush(subColor), null, cell.Bounds, 4, 4);

                        if (cell.Bounds.Width >= 46 && cell.Bounds.Height >= 28)
                        {
                            var textBrush = ChartPalette.GetContrastTextBrush(subColor);
                            var label = cell.Name + "\n" + Format.Bytes(cell.Bytes);
                            DrawText(drawing, label,
                                new Rect(cell.Bounds.X + 6, cell.Bounds.Y + 4, Math.Max(1, cell.Bounds.Width - 12), Math.Max(1, cell.Bounds.Height - 8)),
                                10.5, textBrush);
                        }

                        if (isSubFocused)
                            pendingFocusRects.Add((cell.Bounds, 4));
                    }
                });
            }
            else
            {
                var isAgg = tile.Node == null;
                var cell = new RenderedCell(box, tile.Node, tile.Node?.Parent, tile.Name, tile.Bytes, tile.FamilyIndex, 0, 0, tile.IsSafeHighlight, IsHeader: false, IsAggregate: isAgg);
                hitCells.Add(cell);

                pendingDraws.Add(focusedNode =>
                {
                    var fillColor = tile.IsSafeHighlight
                        ? safeColor
                        : ChartPalette.GetColor(tile.FamilyIndex, 0, 0, isAgg);

                    var isFocused = (tile.Node != null && ReferenceEquals(tile.Node, focusedNode)) || ReferenceEquals(cell, hoveredCell);
                    if (isFocused)
                        fillColor = ChartPalette.BoostForFocus(fillColor);

                    drawing.DrawRoundedRectangle(ThemeManager.FrozenBrush(fillColor), null, box, 6, 6);

                    if (box.Width > 54 && box.Height > 34)
                    {
                        var textBrush = ChartPalette.GetContrastTextBrush(fillColor);
                        var label = tile.Name + "\n" + Format.Bytes(tile.Bytes);
                        DrawText(drawing, label,
                            new Rect(box.X + 9, box.Y + 7, Math.Max(1, box.Width - 18), Math.Max(1, box.Height - 14)),
                            11.5, textBrush);
                    }

                    if (isFocused)
                        pendingFocusRects.Add((box, 6));
                });
            }
        }

        // 若外部选择的是更深层节点，回溯到当前最深可见祖先块
        var focusedVisible = ResolveFocusedVisibleNode(selected);
        foreach (var draw in pendingDraws)
            draw(focusedVisible);

        // 最顶层绘制双层高对比焦点边框
        if (pendingFocusRects.Count > 0)
        {
            var accentColor = ThemeManager.GetColor("AccentPrimaryBrush");
            var innerPen = new Pen(ThemeManager.FrozenBrush(Color.FromArgb(235, 255, 255, 255)), 3.2);
            innerPen.Freeze();
            var accentPen = new Pen(ThemeManager.FrozenBrush(accentColor), 1.9);
            accentPen.Freeze();

            foreach (var (bounds, radius) in pendingFocusRects)
            {
                drawing.DrawRoundedRectangle(null, innerPen, bounds, radius, radius);
                drawing.DrawRoundedRectangle(null, accentPen, bounds, radius, radius);
            }
        }
    }

    private static Color AdjustSafeSubColor(Color safeColor, int siblingIndex)
    {
        var hsl = ChartColorModel.RgbToHsl(new RgbColor(safeColor.R, safeColor.G, safeColor.B));
        var shift = (siblingIndex % 2 == 0 ? 0.045 : -0.045) + (ThemeManager.IsDark ? -0.04 : 0.05);
        var rgb = ChartColorModel.HslToRgb(hsl.H, Math.Clamp(hsl.S - 0.04, 0.35, 0.90), Math.Clamp(hsl.L + shift, 0.25, 0.78));
        return Color.FromRgb(rgb.R, rgb.G, rgb.B);
    }

    private void DrawSingleLineText(DrawingContext drawing, string text, Rect bounds, double size, FontWeight weight, Brush brush)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Inter, Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, weight, FontStretches.Normal),
            size,
            brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = bounds.Width,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        drawing.PushClip(new RectangleGeometry(bounds));
        drawing.DrawText(formatted, bounds.TopLeft);
        drawing.Pop();
    }

    private void DrawText(DrawingContext drawing, string text, Rect bounds, double size, Brush brush, bool centered = false)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Inter, Segoe UI, Microsoft YaHei UI"),
            size,
            brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = bounds.Width,
            MaxTextHeight = bounds.Height,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = centered ? TextAlignment.Center : TextAlignment.Left
        };
        drawing.PushClip(new RectangleGeometry(bounds));
        drawing.DrawText(formatted, bounds.TopLeft);
        drawing.Pop();
    }

    private RenderedCell? Hit(Point point)
    {
        // 优先命中嵌套内部子块（Depth == 1），未命中再检测外框/标题栏（Depth == 0）
        foreach (var cell in hitCells)
            if (cell.Depth > 0 && cell.Bounds.Contains(point))
                return cell;
        foreach (var cell in hitCells)
            if (cell.Depth == 0 && cell.Bounds.Contains(point))
                return cell;
        return null;
    }

    private void OnClick(object sender, MouseButtonEventArgs e)
    {
        var cell = Hit(e.GetPosition(this));
        if (cell == null) return;

        if (cell.Node == null)
        {
            if (cell.ParentNode != null)
            {
                SelectNode(cell.ParentNode);
                NodeSelected?.Invoke(cell.ParentNode);
            }
            else
            {
                SmallItemsSelected?.Invoke();
            }
            e.Handled = true;
            return;
        }

        SelectNode(cell.Node);
        NodeSelected?.Invoke(cell.Node);
        if (e.ClickCount == 2 && cell.Node.IsDirectory && cell.Node.LinkTarget == null)
            NodeOpened?.Invoke(cell.Node);
        e.Handled = true;
    }

    private void OnHover(object sender, MouseEventArgs e)
    {
        var cell = Hit(e.GetPosition(this));
        var nextHovered = cell?.Node ?? cell?.ParentNode;
        if (!ReferenceEquals(hoveredCell, cell) || !ReferenceEquals(hovered, nextHovered))
        {
            hoveredCell = cell;
            hovered = nextHovered;
            InvalidateVisual();
        }

        Cursor = cell == null ? Cursors.Arrow : Cursors.Hand;
        if (cell == null)
        {
            ToolTip = null;
        }
        else if (cell.Node == null && cell.ParentNode != null)
        {
            var pct = cell.ParentNode.Bytes > 0 ? cell.Bytes * 100d / cell.ParentNode.Bytes : 0;
            ToolTip = $"{cell.ParentNode.Name} / {cell.Name} · {Format.Bytes(cell.Bytes)}（占父目录 {pct:F1}%）\n双击标题栏可进入该文件夹查看全部子项。";
        }
        else if (cell.Node == null)
        {
            ToolTip = $"{cell.Name} · {Format.Bytes(cell.Bytes)}\n点击在列表查看本层全部项目。";
        }
        else if (cell.Depth > 0 && cell.ParentNode != null)
        {
            var pct = cell.ParentNode.Bytes > 0 ? cell.Bytes * 100d / cell.ParentNode.Bytes : 0;
            ToolTip = $"{cell.ParentNode.Name} / {cell.Node.Name} · {Format.Bytes(cell.Bytes)}（占父目录 {pct:F1}%）\n{cell.Node.Purpose}\n建议：{cell.Node.Verdict}";
        }
        else
        {
            ToolTip = $"{cell.Node.Name} · {Format.Bytes(cell.Bytes)}\n{cell.Node.Purpose}\n建议：{cell.Node.Verdict}";
        }
    }

    private void OnLeave(object sender, MouseEventArgs e)
    {
        ToolTip = null;
        if (hovered != null || hoveredCell != null)
        {
            hovered = null;
            hoveredCell = null;
            InvalidateVisual();
        }
    }
}
