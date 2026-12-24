namespace DiskAssistant.Core;

public enum AppSortField
{
    Size,
    InstallDate,
    Name,
    Version
}

public static class AppSortHelper
{
    public static IReadOnlyList<T> Sort<T>(
        IEnumerable<T> source,
        AppSortField field,
        bool descending,
        Func<T, long> getBytes,
        Func<T, bool> getIsMeasuring,
        Func<T, string> getName,
        Func<T, string> getSortDate,
        Func<T, string> getVersion)
    {
        var list = source as IList<T> ?? source.ToList();
        if (list.Count <= 1) return list.ToArray();

        IOrderedEnumerable<T> ordered = field switch
        {
            AppSortField.Size => OrderBySize(list, descending, getBytes, getIsMeasuring),
            AppSortField.InstallDate => OrderByStringPresence(list, descending, getSortDate, StringComparer.Ordinal),
            AppSortField.Version => OrderByStringPresence(list, descending, getVersion, StringComparer.OrdinalIgnoreCase),
            _ => descending
                ? list.OrderByDescending(getName, StringComparer.OrdinalIgnoreCase)
                : list.OrderBy(getName, StringComparer.OrdinalIgnoreCase)
        };

        return ordered.ThenBy(getName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IOrderedEnumerable<T> OrderBySize<T>(
        IEnumerable<T> source,
        bool descending,
        Func<T, long> getBytes,
        Func<T, bool> getIsMeasuring)
    {
        // 分桶优先级：已知正体积(0) > 测算中(1) > 无体积/未提供(2)，确保零值永远沉底
        int Bucket(T item)
        {
            var bytes = getBytes(item);
            if (bytes > 0) return 0;
            return getIsMeasuring(item) ? 1 : 2;
        }

        var byBucket = source.OrderBy(Bucket);
        return descending
            ? byBucket.ThenByDescending(getBytes)
            : byBucket.ThenBy(getBytes);
    }

    private static IOrderedEnumerable<T> OrderByStringPresence<T>(
        IEnumerable<T> source,
        bool descending,
        Func<T, string> selector,
        StringComparer comparer)
    {
        var byPresence = source.OrderBy(item => string.IsNullOrWhiteSpace(selector(item)) ? 1 : 0);
        return descending
            ? byPresence.ThenByDescending(selector, comparer)
            : byPresence.ThenBy(selector, comparer);
    }
}
