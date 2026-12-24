namespace CompreiNoTopo.Application;

public static class MarketFeedPaging
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 100;

    public static (int Page, int Limit) Normalize(int? page, int? limit)
    {
        var safePage = page is null or < 1 ? 1 : page.Value;
        var safeLimit = limit is null or < 1 ? DefaultLimit : Math.Min(limit.Value, MaxLimit);
        return (safePage, safeLimit);
    }

    public static IReadOnlyList<T> Slice<T>(IReadOnlyList<T> items, int page, int limit)
    {
        if (items.Count == 0) return Array.Empty<T>();
        var offset = (long)(page - 1) * limit;
        if (offset < 0 || offset >= items.Count) return Array.Empty<T>();
        var start = (int)offset;
        if (start >= items.Count) return Array.Empty<T>();
        var count = Math.Min(limit, items.Count - start);
        var slice = new T[count];
        for (var i = 0; i < count; i++)
        {
            slice[i] = items[start + i];
        }
        return slice;
    }
}
