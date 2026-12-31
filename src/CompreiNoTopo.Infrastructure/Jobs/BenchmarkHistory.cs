using Microsoft.Extensions.Logging;
using CompreiNoTopo.Infrastructure.Caching;
using System.Globalization;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Services;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Jobs;



public sealed class BenchmarkHistory(ILiveQuoteProvider quotes, IHttpClientFactory clients, IMemoryCache cache, ILogger<BenchmarkHistory> logger,
    MarketSourcePolicy? sources = null, TimeProvider? clock = null) : IBenchmarkHistory
{
    private sealed record Index(string Symbol, string Name, string Currency)
    {
        public readonly SemaphoreSlim Gate = new(1);
    }

    private readonly Index[] indices = [
        new("^BVSP", "Ibovespa", "BRL"), new("IFIX", "IFIX", "BRL"),
        new("^GSPC", "S&P 500", "USD"), new("^IXIC", "Nasdaq Composite", "USD"),
        new("^DJI", "Dow Jones", "USD"), new("^FTSE", "FTSE 100", "GBP"),
        new("^N225", "Nikkei 225", "JPY"), new("^GDAXI", "DAX", "EUR"),
        new("IDIV", "IDIV", "BRL"), new("SMLL", "Small Caps", "BRL")
    ];
    private readonly MarketSourcePolicy sources = sources ?? new();
    private readonly TimeProvider clock = clock ?? TimeProvider.System;

    public Task<IndexHistory[]> AllAsync(CancellationToken ct) =>
        Task.WhenAll(indices.Select(index => ReadAsync(index, ct)));

    public async Task<RiskInputs> ForRiskAsync(RiskInputs? configured, CancellationToken ct)
    {
        if (configured?.Ibov != null) return configured;
        var history = await ReadAsync(indices[0], ct);
        var source = cache.Get<string>(SourceKey(indices[0])) == "brapi" ? "brapi ^BVSP" : "Yahoo Finance ^BVSP";
        return new(history.ReturnsPct.Count == 0 ? null : new(source, history.ReturnsPct), configured?.Durations);
    }

    private async Task<IndexHistory> ReadAsync(Index index, CancellationToken ct)
    {
        await index.Gate.WaitAsync(ct);
        try
        {
            var key = "monthly-index:" + index.Symbol;
            var prior = cache.Get<IndexHistory>(key);
            if (prior != null && cache.Get<bool>(key + ":fresh")) return prior;
            var returns = new Dictionary<string, decimal>();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var today = TradingSessions.DayOf(clock.GetUtcNow());
                if (index.Symbol != "IFIX") returns = await CandlesAsync(index, today, false, timeout.Token);
                else if (sources.BrapiFirst(MarketData.Candles))
                {
                    // The feed abroad comes last: for this index its series is the least reliable of the three.
                    using var first = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    first.CancelAfter(TimeSpan.FromSeconds(3));
                    try { returns = await CandlesAsync(index, today, true, first.Token); }
                    catch (Exception e) when (!timeout.IsCancellationRequested) { logger.LogWarning(e, "Série diária de IFIX indisponível"); }
                    if (returns.Count == 0) returns = await TableAsync(today, timeout.Token);
                    if (returns.Count == 0) returns = await CandlesAsync(index, today, false, timeout.Token);
                }
                else
                {
                    returns = await TableAsync(today, timeout.Token);
                    if (returns.Count == 0) returns = await CandlesAsync(index, today, false, timeout.Token);
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(e, "Histórico indisponível para {Symbol}", index.Symbol);
            }
            ct.ThrowIfCancellationRequested();
            var fresh = returns.Count > 0;
            if (prior != null)
                foreach (var item in prior.ReturnsPct) returns.TryAdd(item.Key, item.Value);
            var result = new IndexHistory(index.Symbol, index.Name, index.Currency, returns);
            cache.Store(key, result, TimeSpan.FromDays(2));
            cache.Store(key + ":fresh", true, fresh ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(2));
            return result;
        }
        finally { index.Gate.Release(); }
    }

    private static string SourceKey(Index index) => "monthly-index:" + index.Symbol + ":source";

    private async Task<Dictionary<string, decimal>> CandlesAsync(Index index, DateOnly today, bool brapiOnly, CancellationToken ct)
    {
        var data = await quotes.GetCandlesAsync(index.Symbol, "5y", "1d", ct).WaitAsync(ct);
        // The bare codes of these indices are other assets abroad: the currency and the name have to agree.
        if (data is not { Interval: "1d", IsIntraday: false } || data.Currency != index.Currency ||
            data.ResolvedSymbol != index.Symbol && !(index.Symbol is "IFIX" or "IDIV" or "SMLL" &&
                (data.ResolvedSymbol == index.Symbol + ".SA" || data.ResolvedSymbol == "^" + index.Symbol)) ||
            brapiOnly && data.Clock?.Source != "brapi") return [];
        var returns = Monthly(data.Bars, today);
        if (returns.Count > 0) cache.Store(SourceKey(index), data.Clock?.Source ?? "", TimeSpan.FromDays(2));
        return returns;
    }

    private async Task<Dictionary<string, decimal>> TableAsync(DateOnly today, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var client = clients.CreateClient("MarketUpstream");
            return IfixHistory.Parse(await client.GetStringAsync(IfixHistory.Url, limit.Token), today);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Tabela mensal de IFIX indisponível");
            return [];
        }
    }

    public static Dictionary<string, decimal> Monthly(IEnumerable<CandleBar> bars, DateOnly today)
    {
        var closes = new SortedDictionary<DateOnly, decimal>();
        var current = new DateOnly(today.Year, today.Month, 1);
        foreach (var bar in bars.OrderBy(b => b.Time))
        {
            if (bar.Time is < 0 or > 253402300799L || !double.IsFinite(bar.Close) || bar.Close is < 0.0001 or > 1e12) continue;
            var day = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(bar.Time).UtcDateTime);
            // Reject truncated months, allowing for weekends and exchange holidays.
            if (day >= current || day.Day < DateTime.DaysInMonth(day.Year, day.Month) - 5) continue;
            closes[new(day.Year, day.Month, 1)] = (decimal)bar.Close;
        }
        var result = new Dictionary<string, decimal>();
        foreach (var (month, close) in closes)
            if (closes.TryGetValue(month.AddMonths(-1), out var previous))
                result[month.ToString("yyyy-MM", CultureInfo.InvariantCulture)] = (close / previous - 1) * 100;
        return result;
    }
}
