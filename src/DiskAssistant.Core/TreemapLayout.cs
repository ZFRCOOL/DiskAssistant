namespace DiskAssistant.Core;

public record TreemapRect(int Index, double X, double Y, double Width, double Height);

public static class TreemapLayout
{
    public static IReadOnlyList<TreemapRect> Arrange(IReadOnlyList<long> weights, double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return [];
        if (weights.Any(w => w < 0)) throw new ArgumentOutOfRangeException(nameof(weights));
        var items = weights.Select((weight, index) => (Weight: (double)weight, Index: index)).Where(i => i.Weight > 0).OrderByDescending(i => i.Weight).ToArray();
        if (items.Length == 0) return [];
        var result = new List<TreemapRect>(items.Length);
        var pending = new Stack<(int Start, int End, double Sum, double X, double Y, double W, double H)>();
        pending.Push((0, items.Length, items.Sum(i => i.Weight), 0, 0, width, height));
        while (pending.TryPop(out var area))
        {
            if (area.End - area.Start == 1)
            {
                result.Add(new(items[area.Start].Index, area.X, area.Y, area.W, area.H)); continue;
            }
            var split = area.Start + 1;
            var firstSum = items[area.Start].Weight;
            while (split < area.End - 1 && Math.Abs(firstSum + items[split].Weight - area.Sum / 2) < Math.Abs(firstSum - area.Sum / 2))
            {
                firstSum += items[split].Weight; split++;
            }
            var fraction = firstSum / area.Sum;
            var secondSum = 0d;
            for (var index = split; index < area.End; index++) secondSum += items[index].Weight;
            if (area.W >= area.H)
            {
                var firstWidth = area.W * fraction;
                pending.Push((split, area.End, secondSum, area.X + firstWidth, area.Y, area.W - firstWidth, area.H));
                pending.Push((area.Start, split, firstSum, area.X, area.Y, firstWidth, area.H));
            }
            else
            {
                var firstHeight = area.H * fraction;
                pending.Push((split, area.End, secondSum, area.X, area.Y + firstHeight, area.W, area.H - firstHeight));
                pending.Push((area.Start, split, firstSum, area.X, area.Y, area.W, firstHeight));
            }
        }
        return result;
    }
}
