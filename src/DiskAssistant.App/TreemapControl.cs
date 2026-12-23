using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DiskAssistant.App.Controls;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public sealed class TreemapControl : FrameworkElement
{
    private sealed record Tile(ScanNode? Node, long Bytes, string Name, int TonalIndex, bool IsSafeHighlight, int GroupCount = 0);

    private IReadOnlyList<Tile> tiles = [];
    private IReadOnlyList<TreemapRect> rectangles = [];
    private ScanNode? selected;
    private ScanNode? hovered;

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
        var ordered = nodes.Where(n => n.Bytes > 0).OrderByDescending(n => n.Bytes).ToArray();
        var total = ordered.Sum(n => n.Bytes);
        var visible = ordered.Take(400).TakeWhile((n, index) => index < 12 || n.Bytes >= total * 0.001).ToArray();
        var list = visible
            .Select((n, i) => new Tile(n, n.Bytes, n.Name, Math.Min(i, 4), SunburstControl.IsSafeCleanNode(n, safeHighlightNodes)))
            .ToList();

        if (visible.Length < ordered.Length)
        {
            var remaining = ordered.Skip(visible.Length).ToArray();
            list.Add(new(null, remaining.Sum(n => n.Bytes), $"其他 {remaining.Length:N0} 项", 4, false, remaining.Length));
        }

        tiles = list;
        selected = null;
        hovered = null;
        rectangles = [];
        ToolTip = null;
        InvalidateVisual();
    }

    public void SelectNode(ScanNode? node)
    {
        selected = node;
        InvalidateVisual();
    }

    public ScanNode? HitTestNode(Point point) => Hit(point)?.Node;

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        rectangles = TreemapLayout.Arrange(tiles.Select(t => t.Bytes).ToArray(), ActualWidth, ActualHeight);
        if (rectangles.Count == 0)
        {
            var msg = "暂无可展示的空间分布\n扫描或切换筛选条件后查看";
            DrawText(drawing, msg, new Rect(16, Math.Max(10, ActualHeight / 2 - 24), Math.Max(1, ActualWidth - 32), 60),
                12.5, ThemeManager.GetBrush("InkMutedBrush"), centered: true);
            return;
        }

        var accentColor = ThemeManager.GetColor("AccentPrimaryBrush");
        var safeColor = ThemeManager.GetColor("SafeFocalBrush");
        var accentPen = new Pen(ThemeManager.FrozenBrush(accentColor), 1.8);
        accentPen.Freeze();

        foreach (var area in rectangles)
        {
            var tile = tiles[area.Index];
            var box = new Rect(area.X + 1.5, area.Y + 1.5, Math.Max(0, area.Width - 3), Math.Max(0, area.Height - 3));
            if (box.Width <= 0.5 || box.Height <= 0.5) continue;

            var isFocused = tile.Node != null && (ReferenceEquals(tile.Node, selected) || ReferenceEquals(tile.Node, hovered));
            var fillColor = tile.IsSafeHighlight
                ? safeColor
                : isFocused
                    ? accentColor
                    : SunburstControl.GetTonalColor(tile.TonalIndex);

            var fillBrush = ThemeManager.FrozenBrush(fillColor);
            drawing.DrawRoundedRectangle(fillBrush, tile.IsSafeHighlight && isFocused ? accentPen : null, box, 6, 6);

            if (box.Width > 58 && box.Height > 36)
            {
                var lum = (0.299 * fillColor.R + 0.587 * fillColor.G + 0.114 * fillColor.B) / 255.0;
                var textBrush = lum < 0.62 ? Brushes.White : ThemeManager.GetBrush("InkPrimaryBrush");
                var label = tile.Name + "\n" + Format.Bytes(tile.Bytes);
                DrawText(drawing, label, new Rect(box.X + 10, box.Y + 8, Math.Max(1, box.Width - 20), Math.Max(1, box.Height - 16)), 11.5, textBrush);
            }
        }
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

    private Tile? Hit(Point point)
    {
        foreach (var area in rectangles)
            if (new Rect(area.X, area.Y, area.Width, area.Height).Contains(point))
                return tiles[area.Index];
        return null;
    }

    private void OnClick(object sender, MouseButtonEventArgs e)
    {
        var tile = Hit(e.GetPosition(this));
        if (tile == null) return;
        if (tile.Node == null) { SmallItemsSelected?.Invoke(); return; }
        SelectNode(tile.Node);
        NodeSelected?.Invoke(tile.Node);
        if (e.ClickCount == 2 && tile.Node.IsDirectory && tile.Node.LinkTarget == null)
            NodeOpened?.Invoke(tile.Node);
        e.Handled = true;
    }

    private void OnHover(object sender, MouseEventArgs e)
    {
        var tile = Hit(e.GetPosition(this));
        var nextHovered = tile?.Node;
        if (!ReferenceEquals(hovered, nextHovered))
        {
            hovered = nextHovered;
            InvalidateVisual();
        }
        Cursor = tile == null ? Cursors.Arrow : Cursors.Hand;
        ToolTip = tile == null
            ? null
            : tile.Node == null
                ? $"{tile.Name} · {Format.Bytes(tile.Bytes)}\n点击在列表查看本层全部项目。"
                : $"{tile.Node.Name} · {Format.Bytes(tile.Bytes)}\n{tile.Node.Purpose}\n建议：{tile.Node.Verdict}";
    }

    private void OnLeave(object sender, MouseEventArgs e)
    {
        ToolTip = null;
        if (hovered != null)
        {
            hovered = null;
            InvalidateVisual();
        }
    }
}
