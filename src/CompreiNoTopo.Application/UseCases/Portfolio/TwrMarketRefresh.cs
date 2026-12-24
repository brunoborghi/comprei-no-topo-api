using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public static class TwrMarketRefresh
{
    // Extend the private snapshot only after its cutoff. Never change the shared index.
    public static async Task<ConsolidationMarketContext> ExtendAsync(
        ConsolidationMarketContext context, IEnumerable<PortfolioTransaction> rows,
        ILiveQuoteProvider? provider, CancellationToken ct, TimeProvider? clock = null)
    {
        ct.ThrowIfCancellationRequested();
        if (provider == null || context.DailyBrlPrices is not { Count: > 0 } prices) return context;
        var today = DateOnly.FromDateTime((clock ?? TimeProvider.System).GetUtcNow().ToOffset(TimeSpan.FromHours(-3)).DateTime);
        var cutoffs = new Dictionary<string,DateOnly>(StringComparer.Ordinal);
        foreach (var (ticker, day) in prices.Keys)
            if (day > cutoffs.GetValueOrDefault(ticker)) cutoffs[ticker] = day;
        var baseline = cutoffs.Values.Max();
        var symbols = rows.Where(r =>
                r.Currency == "BRL" && r.AssetClass is "Ações BR" or "FIIs" or "ETFs" or "BDRs" ||
                r.Currency == "USD" && r.AssetClass is "Stocks EUA" or "ETFs")
            .Select(r => (Symbol:r.Ticker?.Trim().ToUpperInvariant() ?? "",r.Currency))
            .Distinct().GroupBy(x => x.Symbol).Where(g => g.Count() == 1).Select(g => g.Single())
            .Where(x => x.Currency == "BRL" ? Regex.IsMatch(x.Symbol, "^[A-Z][A-Z0-9]{3}[0-9]{1,2}$")
                : x.Symbol != "DOC" && Regex.IsMatch(x.Symbol, "^[A-Z]{1,5}(-[A-Z])?$"))
            .Where(x => cutoffs.GetValueOrDefault(x.Symbol, baseline) < today.AddDays(-1))
            .Select(x => (x.Symbol,x.Currency,Exchange:x.Currency == "USD" ? x.Symbol : x.Symbol + ".SA"))
            .ToArray();
        if (symbols.Length == 0) return context;
        var additions = new ConcurrentDictionary<(string, DateOnly), decimal>();
        void Apply(string symbol, string currency, IReadOnlyDictionary<DateOnly,double> series)
        {
            var cutoff = cutoffs.GetValueOrDefault(symbol,baseline);
            foreach (var (date, price) in series)
            {
                if (date <= cutoff || date >= today || !double.IsFinite(price) || price <= 0) continue;
                decimal? rate = currency == "USD"
                    ? ObservedReturns.PtaxSale(date,context.DailyPtaxSales)?.Rate : 1m;
                if (rate is not > 0 || price >= (double)decimal.MaxValue / Math.Max(1,(double)rate.Value)) continue;
                var close = (decimal)price * rate.Value;
                if (close > 0) additions.TryAdd((symbol, date), close);
            }
        }
        // Restore *all* observations before starting the bounded external market refresh.
        var saved = await provider.RestoreDailyClosesAsync(symbols.Select(x => x.Exchange).ToArray(),ct);
        foreach (var (symbol,currency,exchange) in symbols)
            if (saved.TryGetValue(exchange,out var history)) Apply(symbol,currency,history);
        var stale = symbols.Where(x => !saved.TryGetValue(x.Exchange,out var history) ||
            !history.ContainsKey(today.AddDays(-1))).ToArray();
        // Rotate the external request window so a long list of inactive symbols cannot starve the tail.
        // Even a short list can exceed the time budget. Vary the first group every day.
        var stride = stale.Length % 127 == 0 ? 1 : 127;
        var offset = stale.Length == 0 ? 0 : (int)((long)today.DayNumber * stride % stale.Length);
        var pending = stale.Skip(offset).Concat(stale.Take(offset)).Take(128);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        await Parallel.ForEachAsync(pending, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (instrument, _) =>
            {
                var (symbol,currency,exchangeSymbol) = instrument;
                if (budget.IsCancellationRequested) return;
                try
                {
                    var cutoff = cutoffs.GetValueOrDefault(symbol, baseline);
                    var series = await provider.GetClosedPricesAsync(exchangeSymbol, cutoff, today, budget.Token);
                    Apply(symbol,currency,series);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException or InvalidDataException or TimeoutException) { }
            });
        ct.ThrowIfCancellationRequested();
        if (additions.IsEmpty) return context;
        var extended = new Dictionary<(string, DateOnly), decimal>(prices);
        foreach (var item in additions) extended.TryAdd(item.Key, item.Value);
        return context with { DailyBrlPrices = extended };
    }
}
