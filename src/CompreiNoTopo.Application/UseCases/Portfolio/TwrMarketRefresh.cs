using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public static class TwrMarketRefresh
{
    // Extend the private snapshot only after its cutoff, or since the purchase for a bond or a coin
    // it never had. Never change the shared index.
    public static Task<ConsolidationMarketContext> ExtendAsync(
        ConsolidationMarketContext context, IEnumerable<PortfolioTransaction> rows,
        ILiveQuoteProvider? provider, CancellationToken ct, TimeProvider? clock = null) =>
        ExtendAtAsync(context, rows, provider, ct, (clock ?? TimeProvider.System).GetUtcNow());

    internal static async Task<ConsolidationMarketContext> ExtendAtAsync(
        ConsolidationMarketContext context, IEnumerable<PortfolioTransaction> rows,
        ILiveQuoteProvider? provider, CancellationToken ct, DateTimeOffset instant)
    {
        ct.ThrowIfCancellationRequested();
        if (provider == null || context.DailyBrlPrices is not { Count: > 0 } prices) return context;
        var today = DateOnly.FromDateTime(instant.ToOffset(TimeSpan.FromHours(-3)).DateTime);
        var cutoff = prices.Keys.Max(k => k.Day);
        var released = prices.Keys.Select(k => k.Symbol).ToHashSet();
        var since = rows.GroupBy(r => r.Ticker?.Trim().ToUpperInvariant() ?? "")
            .ToDictionary(g => g.Key, g => g.Select(r => r.Date).Min(StringComparer.Ordinal));
        // The release rules wherever it has the symbol. The candles of a share are adjusted by later splits
        // and the price of a bond falls with each coupon the ledger does not have: neither goes back.
        // The stored closes of B3 are the ones traded, right for the quantity of their own day: they do.
        DateOnly From(string symbol, bool whole) => whole && !released.Contains(symbol) &&
            DateOnly.TryParseExact(since[symbol], "yyyy-MM-dd", out var first) && first <= cutoff ? first : cutoff.AddDays(1);
        var symbols = rows.Where(r =>
                r.Currency == "BRL" && r.AssetClass is "Ações BR" or "FIIs" or "ETFs" or "BDRs" or PortfolioConstants.ListedFunds ||
                r.Currency == "USD" && r.AssetClass is "Stocks EUA" or "ETFs" || r.AssetClass == "Cripto")
            // A coin is quoted in dollars, whatever currency paid for it.
            .Select(r => (Symbol: r.Ticker?.Trim().ToUpperInvariant() ?? "",
                Currency: r.AssetClass == "Cripto" ? "USD" : r.Currency, Coin: r.AssetClass == "Cripto"))
            .Distinct().GroupBy(x => x.Symbol).Where(g => g.Count() == 1).Select(g => g.Single())
            .Where(x => x.Coin ? MarketSymbols.CryptoBases.Contains(CoinBase(x.Symbol))
                : x.Currency == "BRL" ? Regex.IsMatch(x.Symbol, "^[A-Z][A-Z0-9]{3}[0-9]{1,2}$")
                : x.Symbol != "DOC" && Regex.IsMatch(x.Symbol, "^[A-Z]{1,5}$"))
            .Where(x => From(x.Symbol, x.Coin || x.Currency == "BRL") < today)
            .Take(128).ToList();
        var additions = new ConcurrentDictionary<(string, DateOnly), decimal>();
        // Already read with the current prices. Only the ticker exactly as the ledger has it.
        foreach (var bond in Bonds(rows))
        {
            var from = From(bond, !bond.Contains("JS", StringComparison.Ordinal));
            foreach (var (date, unit) in context.DailyTreasuryPu?.GetValueOrDefault(bond) ?? new Dictionary<DateOnly, double>())
                if (date >= from && date < today && double.IsFinite(unit) && unit > 0 && unit < (double)decimal.MaxValue)
                    additions[(bond, date)] = (decimal)unit;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        var traded = await TradedAsync(provider, [.. symbols.Where(x => !x.Coin && x.Currency == "BRL").Select(x => x.Symbol)], budget.Token, ct);
        var pending = new List<(string Symbol, string Currency, bool Coin, DateOnly From)>();
        foreach (var (symbol, currency, coin) in symbols)
        {
            var from = From(symbol, coin);
            if (!coin && currency == "BRL" && traded?.Raw.GetValueOrDefault(symbol) is { Count: > 0 } closes)
            {
                var first = From(symbol, true);
                foreach (var (date, close) in closes)
                    if (date >= first && date < today && double.IsFinite(close) && close > 0 && close < (double)decimal.MaxValue)
                        additions[(symbol, date)] = (decimal)close;
                // Only what the store does not have yet is asked of the network.
                var last = closes.Keys.Max();
                if (last >= traded.Sessions.Before(today).Date) continue;
                if (last >= from) from = last.AddDays(1);
            }
            if (from < today) pending.Add((symbol, currency, coin, from));
        }
        await Parallel.ForEachAsync(pending, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (instrument, _) =>
            {
                var (symbol, currency, coin, from) = instrument;
                if (budget.IsCancellationRequested) return;
                try
                {
                    var exchangeSymbol = coin ? CoinBase(symbol) + "-USD" : currency == "USD" ? symbol : symbol + ".SA";
                    var series = await provider.GetDailyHistoryAsync(exchangeSymbol, budget.Token)
                        .WaitAsync(budget.Token);
                    if (series is not { Interval: "1d", IsIntraday: false } || series.Currency != currency ||
                        // A share of B3 has one name in each source. Anything else has to be the exact symbol asked.
                        (!coin && currency == "BRL" ? BrapiSymbols.Canonical(series.ResolvedSymbol) != symbol
                            : series.ResolvedSymbol != exchangeSymbol)) return;
                    foreach (var bar in series.Bars)
                    {
                        if (!double.IsFinite(bar.Close) || bar.Close <= 0 || bar.Close >= (double)decimal.MaxValue ||
                            bar.Time < 0 || bar.Time > 253402300799L) continue;
                        var date = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(bar.Time).UtcDateTime);
                        if (date < from || date >= today) continue;
                        decimal? rate = currency == "USD"
                            ? ObservedReturns.PtaxSale(date, context.DailyPtaxSales)?.Rate : 1m;
                        if (rate is not > 0 || bar.Close >= (double)decimal.MaxValue / Math.Max(1, (double)rate.Value)) continue;
                        var close = (decimal)bar.Close * rate.Value;
                        if (close > 0) additions[(symbol, date)] = close;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException or InvalidDataException or TimeoutException) { }
            });
        ct.ThrowIfCancellationRequested();
        if (traded != null) context = context with { ExchangeSessions = traded.Sessions };
        if (additions.IsEmpty) return context;
        var extended = new Dictionary<(string, DateOnly), decimal>(prices);
        foreach (var item in additions) extended.TryAdd(item.Key, item.Value);
        return context with
        {
            DailyBrlPrices = extended,
            UnreleasedPrices = additions.Keys.Select(k => k.Item1).Where(s => !released.Contains(s)).ToHashSet()
        };
    }

    private static async Task<TradedCloses?> TradedAsync(ILiveQuoteProvider provider, string[] symbols, CancellationToken budget, CancellationToken ct)
    {
        if (symbols.Length == 0) return null;
        try { return await provider.GetTradedClosesAsync(symbols, budget).WaitAsync(budget); }
        // The candles after the release are still there.
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    internal static string[] Bonds(IEnumerable<PortfolioTransaction> rows) =>
        [.. rows.Where(r => r.Currency == "BRL" && PortfolioConstants.NormalizeAssetClass(r.AssetClass) == "Tesouro")
            .Select(r => r.Ticker?.Trim().ToUpperInvariant() ?? "").Distinct()];

    private static string CoinBase(string symbol) =>
        symbol.EndsWith("-USD", StringComparison.Ordinal) ? symbol[..^4] : symbol;
}
