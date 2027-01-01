using System.Text.Json;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market;

// The prices of the assets to discover abroad: shares and funds of the US, and coins.
public sealed partial class MarketProxyService
{
    /// The most symbols the source takes in one request.
    private const int SparkLimit = 20;
    /// The list does not wait longer for its prices. The read goes on, and the next page finds it kept.
    private static readonly TimeSpan DiscoveryWait = TimeSpan.FromSeconds(6);

    private readonly SharedReads<BrapiKept<LiveQuoteEntry>> _discoveryReads = new();

    private static string DiscoverySymbol(SearchResultItem item) => ToYahooCandidates(item.Symbol)[0];

    private DateTimeOffset DiscoveryDue(string symbol, BrapiKept<LiveQuoteEntry> kept)
    {
        if (kept.Failed) return kept.At + BrapiRetryAge;
        var market = _sessions.At(MarketSessions.MarketOf(symbol), kept.At);
        if (market.Open) return kept.At + _settings.Seconds("market.quote.openSeconds");
        var closed = kept.At + _settings.Seconds("market.quote.closedSeconds");
        return market.NextChangeAt < closed ? market.NextChangeAt.Value : closed;
    }

    /// Each item with the last price of its source and the time of that trade, or without a price and with the reason.
    private async Task<List<SearchResultItem>> WithPricesAsync(List<SearchResultItem> items, CancellationToken ct)
    {
        if (items.Count == 0) return items;
        var symbols = items.Select(DiscoverySymbol).Where(IsSafeSymbol).Distinct(StringComparer.Ordinal).ToList();
        static string Key(string symbol) => "discovery:price:" + symbol;
        Dictionary<string, BrapiKept<LiveQuoteEntry>> known;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(DiscoveryWait);
        try
        {
            known = await _discoveryReads.ReadAsync(symbols, s => Kept<LiveQuoteEntry>(Key(s), k => DiscoveryDue(s, k)), async due =>
            {
                var read = new Dictionary<string, BrapiKept<LiveQuoteEntry>>(StringComparer.Ordinal);
                foreach (var part in due.Chunk(SparkLimit))
                {
                    var quotes = await ReadSparkAsync(part, CancellationToken.None);
                    var now = _clock.GetUtcNow();
                    foreach (var symbol in part)
                    {
                        var kept = read[symbol] = new(quotes?.GetValueOrDefault(symbol), now, quotes is null);
                        Keep(Key(symbol), kept, DiscoveryDue(symbol, kept) - now);
                    }
                }
                return read;
            }, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            known = [];
        }
        return [.. items.Select(item =>
        {
            var kept = known.GetValueOrDefault(DiscoverySymbol(item));
            return MarketTrace.Quoted(item, "yahoo", kept?.Value is { } quote && quote.Currency == item.Currency ? quote : null,
                kept is null or { Failed: true } ? "source_unavailable" : "not_covered", kept?.At ?? _clock.GetUtcNow());
        })];
    }

    /// Null when the source failed. A symbol it does not know, or whose price has no date, is left out.
    private async Task<Dictionary<string, LiveQuoteEntry>?> ReadSparkAsync(string[] symbols, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("MarketUpstream");
        foreach (var host in YahooHosts)
        {
            try
            {
                using var response = await client.GetAsync(
                    $"{host}/v7/finance/spark?symbols={string.Join(',', symbols.Select(Uri.EscapeDataString))}&range=5d&interval=1d", ct);
                // None of the symbols is known. It is an answer, and not a failure.
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound &&
                    (await response.Content.ReadAsStringAsync(ct)).Contains("No data found", StringComparison.Ordinal)) return [];
                if (!response.IsSuccessStatusCode) continue;
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                var quotes = new Dictionary<string, LiveQuoteEntry>(StringComparer.Ordinal);
                foreach (var row in doc.RootElement.GetProperty("spark").GetProperty("result").EnumerateArray())
                {
                    if (GetString(row, "symbol") is not { } symbol || !symbols.Contains(symbol) ||
                        !row.TryGetProperty("response", out var series) || series.ValueKind != JsonValueKind.Array || series.GetArrayLength() == 0 ||
                        !series[0].TryGetProperty("meta", out var meta) || GetString(meta, "symbol") != symbol ||
                        GetNullableDouble(meta, "regularMarketPrice") is not (> 0 and var price) || !double.IsFinite(price) ||
                        GetString(meta, "currency")?.ToUpperInvariant() is not { } currency) continue;
                    var quote = Stamp(new LiveQuoteEntry(symbol, Math.Round(price, 4), null, currency, "yahoo", _clock.GetUtcNow().ToString("O")), meta, series[0]);
                    if (quote.Clock?.TradedAt is not null) quotes[symbol] = quote;
                }
                return quotes;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or JsonException or InvalidOperationException
                or KeyNotFoundException or OperationCanceledException or IOException or TimeoutException)
            {
                // Try the other host.
            }
        }
        return null;
    }
}
