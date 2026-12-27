using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Market;

public sealed record MarketQuotesPage(Dictionary<string, LiveQuoteEntry> Quotes, int LiveCount,
    int RequestedCount, string FetchedAt);

public sealed class QueryMarketQuotes(ILiveQuoteProvider market, TimeProvider clock)
{
    public async Task<MarketQuotesPage> ExecuteAsync(string[] list, CancellationToken ct)
    {
        var quotes = new Dictionary<string, LiveQuoteEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in list.Chunk(35))
            foreach (var quote in await market.GetQuotesAsync(batch, ct)) quotes[quote.Key] = quote.Value;
        return new(quotes, quotes.Count, list.Length, clock.GetUtcNow().ToString("O"));
    }
}
