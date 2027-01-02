using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

/// The street mode, which the app writes in its own database. Neither the owner nor the state goes to the log.
public sealed class NamedStreetModeReader(NamedAlertStore store, IMemoryCache cache, ILogger<NamedStreetModeReader> logger) : IStreetModeReader
{
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(5), ReadLimit = TimeSpan.FromSeconds(5);

    public async Task<bool?> IsOnAsync(string owner, CancellationToken ct)
    {
        var key = "street:" + owner;
        if (cache.TryGetValue(key, out bool kept)) return kept;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(ReadLimit);
            return cache.Store(key, await store.StreetModeAsync(owner, limit.Token), Keep);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Not kept: the next one asks again.
            logger.LogWarning("Modo rua não lido. {Kind}", ex.GetType().Name);
            return null;
        }
    }
}
