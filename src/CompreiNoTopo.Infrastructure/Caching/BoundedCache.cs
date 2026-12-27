using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Caching;

// The shared cache is accounted in entries. The portfolio cache has its own byte budget.
public static class BoundedCache
{
    public static T Store<T>(this IMemoryCache cache, object key, T value, TimeSpan? ttl = null)
    {
        var options = new MemoryCacheEntryOptions().SetSize(1);
        if (ttl.HasValue) options.SetAbsoluteExpiration(ttl.Value);
        return cache.Set(key, value, options);
    }
    public static T Store<T>(this IMemoryCache cache, object key, T value, DateTimeOffset until) =>
        cache.Set(key, value, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(until));
}
