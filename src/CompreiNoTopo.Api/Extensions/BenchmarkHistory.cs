using System.Globalization;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Services;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Api.Extensions;

public sealed record IndexHistory(string Symbol, string Name, string Currency, IReadOnlyDictionary<string,decimal> ReturnsPct);

public sealed class BenchmarkHistory(ILiveQuoteProvider quotes, IHttpClientFactory clients, IMemoryCache cache, ILogger<BenchmarkHistory> logger)
{
    private sealed record Index(string Symbol, string Name, string Currency)
    {
        public readonly SemaphoreSlim Gate = new(1);
    }

    private readonly Index[] indices = [
        new("^BVSP", "Ibovespa", "BRL"), new("IFIX", "IFIX", "BRL"),
        new("^GSPC", "S&P 500", "USD"), new("^IXIC", "Nasdaq Composite", "USD"),
        new("^DJI", "Dow Jones", "USD"), new("^FTSE", "FTSE 100", "GBP"),
        new("^N225", "Nikkei 225", "JPY"), new("^GDAXI", "DAX", "EUR")
    ];

    public Task<IndexHistory[]> AllAsync(CancellationToken ct) =>
        Task.WhenAll(indices.Select(index => ReadAsync(index, ct)));

    public async Task<RiskInputs> ForRiskAsync(RiskInputs? configured, CancellationToken ct)
    {
        if (configured?.Ibov != null) return configured;
        var history = await ReadAsync(indices[0], ct);
        return new(history.ReturnsPct.Count == 0 ? null : new("Yahoo Finance ^BVSP", history.ReturnsPct), configured?.Durations);
    }

    private async Task<IndexHistory> ReadAsync(Index index, CancellationToken ct)
    {
        await index.Gate.WaitAsync(ct);
        try
        {
            var key = "monthly-index:" + index.Symbol;
            var prior = cache.Get<IndexHistory>(key);
            if (prior != null && cache.Get<bool>(key + ":fresh")) return prior;
            var returns = new Dictionary<string,decimal>();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-3));
                if (index.Symbol == "IFIX")
                {
                    using var sourceTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    sourceTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                    try
                    {
                        using var client = clients.CreateClient("MarketUpstream");
                        var html = await client.GetStringAsync(IfixHistory.Url, sourceTimeout.Token);
                        returns = IfixHistory.Parse(html, today);
                    }
                    catch (Exception e) when (!timeout.IsCancellationRequested)
                    {
                        logger.LogWarning(e, "Tabela mensal de IFIX indisponível");
                    }
                }
                var data = returns.Count > 0 ? null : await quotes.GetCandlesAsync(index.Symbol, "5y", "1d", timeout.Token).WaitAsync(timeout.Token);
                if (data is { Interval: "1d", IsIntraday: false } && data.Currency == index.Currency &&
                    (data.ResolvedSymbol == index.Symbol || index.Symbol == "IFIX" && data.ResolvedSymbol is "IFIX.SA" or "^IFIX"))
                    returns = Monthly(data.Bars, today);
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
            cache.Set(key, result, TimeSpan.FromDays(2));
            cache.Set(key + ":fresh", true, fresh ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(2));
            return result;
        }
        finally { index.Gate.Release(); }
    }

    public static Dictionary<string,decimal> Monthly(IEnumerable<CandleBar> bars, DateOnly today)
    {
        var closes = new SortedDictionary<DateOnly,decimal>();
        var current = new DateOnly(today.Year, today.Month, 1);
        foreach (var bar in bars.OrderBy(b => b.Time))
        {
            if (bar.Time is < 0 or > 253402300799L || !double.IsFinite(bar.Close) || bar.Close is < 0.0001 or > 1e12) continue;
            var day = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(bar.Time).UtcDateTime);
            // Reject truncated months, allowing for weekends and exchange holidays.
            if (day >= current || day.Day < DateTime.DaysInMonth(day.Year, day.Month) - 5) continue;
            closes[new(day.Year, day.Month, 1)] = (decimal)bar.Close;
        }
        var result = new Dictionary<string,decimal>();
        foreach (var (month, close) in closes)
            if (closes.TryGetValue(month.AddMonths(-1), out var previous))
                result[month.ToString("yyyy-MM", CultureInfo.InvariantCulture)] = (close / previous - 1) * 100;
        return result;
    }
}
