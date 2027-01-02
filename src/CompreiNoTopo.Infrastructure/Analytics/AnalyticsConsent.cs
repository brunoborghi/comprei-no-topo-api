using System.Collections.Concurrent;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Analytics;

/// Whether the owner lets the use be measured, which the app writes in its own database. Neither the owner nor the choice goes to the log.
public sealed class AnalyticsConsent
{
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10), ReadLimit = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _reading = new(StringComparer.Ordinal);
    private readonly Func<string, CancellationToken, Task<bool>> _read;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AnalyticsConsent> _logger;

    public AnalyticsConsent(NamedAlertStore store, IMemoryCache cache, ILogger<AnalyticsConsent> logger) : this(store.AnalyticsEnabledAsync, cache, logger) { }

    internal AnalyticsConsent(Func<string, CancellationToken, Task<bool>> read, IMemoryCache cache, ILogger<AnalyticsConsent> logger) =>
        (_read, _cache, _logger) = (read, cache, logger);

    /// False also when it could not be read. The events of one account that go out together ask once.
    public async Task<bool> AllowsAsync(string account, CancellationToken ct) => _cache.TryGetValue(Key(account), out bool kept) ? kept
        : await _reading.GetOrAdd(account, a => new(() => ReadAsync(a))).Value.WaitAsync(ct);

    private static string Key(string account) => "analytics:" + account;

    private async Task<bool> ReadAsync(string account)
    {
        try
        {
            using var limit = new CancellationTokenSource(ReadLimit);
            return _cache.Store(Key(account), await _read(account, limit.Token), Keep);
        }
        catch (Exception ex)
        {
            // Not kept: the next event asks again.
            _logger.LogWarning("Preferência de medição não lida. {Kind}", ex.GetType().Name);
            return false;
        }
        finally { _reading.TryRemove(account, out _); }
    }
}
