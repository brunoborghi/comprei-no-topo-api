using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Tests.Application;

internal class OfflineQuoteProvider(Dictionary<string, LiveQuoteEntry>? quotes = null) : ILiveQuoteProvider
{
    public virtual Task<Dictionary<string, LiveQuoteEntry>> GetQuotesAsync(string[] tickers, CancellationToken ct) =>
        Task.FromResult(quotes ?? new Dictionary<string, LiveQuoteEntry>());

    public Task<CandleResponsePayload?> GetDailyHistoryAsync(string symbol, CancellationToken ct) =>
        GetCandlesAsync(symbol, "1y", "1d", ct);

    public virtual Task<TradedCloses?> GetTradedClosesAsync(IReadOnlyCollection<string> tickers, CancellationToken ct) =>
        Task.FromResult<TradedCloses?>(null);

    public virtual Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct) =>
        Task.FromResult<CandleResponsePayload?>(null);

    public virtual Task<IReadOnlyDictionary<string, List<ServerCorporateEvent>>> GetCorporateEventsBatchAsync(
        IReadOnlyList<string> tickers, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, List<ServerCorporateEvent>>>(new Dictionary<string, List<ServerCorporateEvent>>());

    public async Task<CorporateEventsBatch> GetCorporateEventsCoverageAsync(IReadOnlyList<string> tickers, CancellationToken ct,
        IReadOnlySet<string>? held = null) =>
        new(await GetCorporateEventsBatchAsync(tickers, ct), new Dictionary<string, DateOnly>(), new HashSet<string>());

    public virtual Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>> GetMonthlyClosesBatchAsync(
        IReadOnlyList<string> tickers, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>>(
            new Dictionary<string, IReadOnlyDictionary<string, double>>());
}
