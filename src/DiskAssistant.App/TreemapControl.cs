using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public sealed class TreemapControl : FrameworkElement
{
    private record Tile(ScanNode? Node, long Bytes, string Name, int GroupCount = 0);
    private IReadOnlyList<Tile> tiles = [];
    private IReadOnlyList<TreemapRect> rectangles = [];
    private ScanNode? selected;
    public event Action<ScanNode>? NodeSelected;
    public event Action<ScanNode>? NodeOpened;
    public event Action? SmallItemsSelected;
    public int VisibleTileCount => tiles.Count;
    public long RepresentedBytes => tiles.Sum(t => t.Bytes);
    public TreemapControl()
    {
        ClipToBounds = true;
        MouseLeftButtonDown += OnClick;
        MouseMove += OnHover;
        MouseLeave += (_, _) => ToolTip = null;
        SizeChanged += (_, _) => InvalidateVisual();
    }
    public void SetNodes(IEnumerable<ScanNode> nodes)
    {
        // Aggregate tiny entries without dropping their bytes or creating thousands of UI elements.
        var ordered = nodes.Where(n => n.Bytes > 0).OrderByDescending(n => n.Bytes).ToArray();
        var total = ordered.Sum(n => n.Bytes);
        var visible = ordered.Take(400).TakeWhile((n, index) => index < 12 || n.Bytes >= total * 0.001).ToArray();
        var list = visible.Select(n => new Tile(n, n.Bytes, n.Name)).ToList();
        if (visible.Length < ordered.Length)
        {
            var remaining = ordered.Skip(visible.Length).ToArray();
            list.Add(new(null, remaining.Sum(n => n.Bytes), $"其他 {remaining.Length:N0} 项", remaining.Length));
        }
        tiles = list; selected = null; rectangles = []; ToolTip = null;
        InvalidateVisual();
    }
    public void SelectNode(ScanNode node) { selected = node; InvalidateVisual(); }
    public ScanNode? HitTestNode(Point point) => Hit(point)?.Node;
    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        rectangles = TreemapLayout.Arrange(tiles.Select(t => t.Bytes).ToArray(), ActualWidth, ActualHeight);
        if (rectangles.Count == 0)
        {
            DrawText(drawing, "扫描后在这里查看空间分布\n空文件和未读取内容没有可表示的面积", new Rect(15, Math.Max(10, ActualHeight / 2 - 30), Math.Max(1, ActualWidth - 30), 75), 13, Brushes.Gray);
            return;
        }
        foreach (var area in rectangles)
        {
            var tile = tiles[area.Index];
            var box = new Rect(area.X + 1, area.Y + 1, Math.Max(0, area.Width - 2), Math.Max(0, area.Height - 2));
            var fill = new SolidColorBrush(ColorFor(tile.Node));
            fill.Freeze();
            drawing.DrawRoundedRectangle(fill, null, box, 4, 4);
            if (tile.Node != null && tile.Node == selected && box.Width > 4 && box.Height > 4)
                drawing.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(31, 83, 65)), 2), box, 4, 4);
            if (box.Width > 52 && box.Height > 35)
            {
                var label = tile.Name + "\n" + Format.Bytes(tile.Bytes);
                DrawText(drawing, label, new Rect(box.X + 9, box.Y + 8, Math.Max(1, box.Width - 18), Math.Max(1, box.Height - 16)), 12, new SolidColorBrush(Color.FromRgb(35, 62, 53)));
            }
        }
    }
    private void DrawText(DrawingContext drawing, string text, Rect bounds, double size, Brush brush)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI, Microsoft YaHei UI"), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        { MaxTextWidth = bounds.Width, MaxTextHeight = bounds.Height, Trimming = TextTrimming.CharacterEllipsis };
        drawing.PushClip(new RectangleGeometry(bounds));
        drawing.DrawText(formatted, bounds.TopLeft);
        drawing.Pop();
    }
    private Tile? Hit(Point point)
    {
        foreach (var area in rectangles)
            if (new Rect(area.X, area.Y, area.Width, area.Height).Contains(point)) return tiles[area.Index];
        return null;
    }
    private void OnClick(object sender, MouseButtonEventArgs e)
    {
        var tile = Hit(e.GetPosition(this));
        if (tile == null) return;
        if (tile.Node == null) { SmallItemsSelected?.Invoke(); return; }
        SelectNode(tile.Node);
        NodeSelected?.Invoke(tile.Node);
        if (e.ClickCount == 2 && tile.Node.IsDirectory) NodeOpened?.Invoke(tile.Node);
        e.Handled = true;
    }
    private void OnHover(object sender, MouseEventArgs e)
    {
        var tile = Hit(e.GetPosition(this));
        Cursor = tile == null ? Cursors.Arrow : Cursors.Hand;
        ToolTip = tile == null ? null : tile.Node == null ? $"{tile.Name} · {Format.Bytes(tile.Bytes)}\n点击在列表查看本层全部项目。" :
            $"{tile.Node.Name} · {Format.Bytes(tile.Bytes)}\n{tile.Node.Purpose}\n{tile.Node.Verdict}\n{tile.Node.Path}";
    }
    private static Color ColorFor(ScanNode? node)
    {
        if (node == null) return Color.FromRgb(205, 215, 207);
        if (node.IsDirectory) return Color.FromRgb(151, 190, 169);
        var extension = System.IO.Path.GetExtension(node.Path).ToLowerInvariant();
        return extension switch
        {
            ".gguf" or ".safetensors" or ".onnx" or ".ckpt" or ".pt" or ".pth" => Color.FromRgb(192, 171, 213),
            ".mp4" or ".mkv" or ".jpg" or ".jpeg" or ".png" or ".mp3" or ".mov" => Color.FromRgb(225, 192, 151),
            ".exe" or ".dll" or ".pyd" or ".cs" or ".py" or ".js" => Color.FromRgb(159, 184, 211),
            _ => Color.FromRgb(194, 207, 198)
        };
    }
}
