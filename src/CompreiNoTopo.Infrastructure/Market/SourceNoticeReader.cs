using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market;

/// One read of each document an hour, of that field only, and none when brapi is not the first source of income.
public sealed class SourceNoticeReader(ISharedMarketRepository market, IMemoryCache cache, MarketSourcePolicy sources,
    ILogger<SourceNoticeReader> logger) : ISourceNoticeReader
{
    private static readonly TimeSpan Kept = TimeSpan.FromHours(1), Limit = TimeSpan.FromSeconds(2);

    public async Task<List<SourceNotice>> ReadAsync(IReadOnlyCollection<string> tickers, CancellationToken ct)
    {
        if (!sources.BrapiFirst(MarketData.Dividends) || !market.IsConfigured) return [];
        static string Key(string ticker) => "divergences:" + ticker;
        var known = new Dictionary<string, IReadOnlyList<DividendDivergence>>(StringComparer.Ordinal);
        var due = new List<string>();
        foreach (var ticker in tickers.Where(MarketProxyService.IsBrazilianExchangeTicker))
            if (cache.TryGetValue(Key(ticker), out IReadOnlyList<DividendDivergence>? kept) && kept is not null) known[ticker] = kept;
            else due.Add(ticker);
        if (due.Count > 0)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit);
            try
            {
                var read = await market.GetDividendDivergencesAsync(due, limit.Token);
                foreach (var ticker in due) known[ticker] = cache.Store(Key(ticker), read.GetValueOrDefault(ticker) ?? [], Kept);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The portfolio is not held back by a notice.
                logger.LogWarning("Divergências de proventos não lidas. {Kind}", ex.GetType().Name);
            }
        }
        return [.. known.Where(k => k.Value.Count > 0).OrderBy(k => k.Key, StringComparer.Ordinal)
            .Select(k => new SourceNotice(k.Key, SourceNotice.Divergence, k.Value.Count, k.Value.Select(d => d.ExDate).Max(StringComparer.Ordinal)!))];
    }
}
