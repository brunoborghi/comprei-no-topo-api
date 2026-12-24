using CompreiNoTopo.Application.Abstractions;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

/// Native currency only. A missing PTAX observation must not poison the shared cache.
public static class DailyCloseHistory
{
    public static async Task<IReadOnlyDictionary<DateOnly,double>> ReadAsync(ILiveQuoteProvider provider,
        ISharedMarketRepository? store, string symbol, DateOnly after, DateOnly today, CancellationToken ct,
        IReadOnlyDictionary<DateOnly,double>? restored = null)
    {
        ct.ThrowIfCancellationRequested();
        var result = new Dictionary<DateOnly,double>();
        static bool Valid(double price) => price > 0 && price < (double)decimal.MaxValue;
        if (restored != null || store?.IsConfigured == true)
        {
            var saved = restored ?? await store!.ReadDailyClosesAsync(symbol, ct);
            foreach (var (day,price) in saved)
                if (day > after && day < today && Valid(price)) result[day] = price;
        }
        var latest = result.Keys.DefaultIfEmpty(after).Max();
        if (latest >= today.AddDays(-1)) return result;
        var lag = today.DayNumber - latest.DayNumber;
        // Request overlapping history so a short response does not leave a permanent gap.
        var range = lag <= 20 ? "1mo" : lag <= 75 ? "3mo" : lag <= 160 ? "6mo" : "1y";
        var currency = symbol.EndsWith(".SA",StringComparison.Ordinal) ? "BRL" : "USD";
        try
        {
            var series = await provider.GetCandlesAsync(symbol, range, "1d", ct).WaitAsync(ct);
            if (series is not { Interval: "1d", IsIntraday: false } || series.Currency != currency ||
                series.ResolvedSymbol != symbol) return result;
            var additions = new Dictionary<DateOnly,double>();
            foreach (var bar in series.Bars)
            {
                if (!Valid(bar.Close) || bar.Time is < 0 or > 253402300799L) continue;
                var date = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(bar.Time).UtcDateTime);
                if (date > after && date < today && result.TryAdd(date,bar.Close))
                    additions.Add(date,bar.Close);
            }
            if (additions.Count > 0 && store?.IsConfigured == true)
                await store.AppendDailyClosesAsync(symbol, additions, ct);
        }
        catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException or
            InvalidDataException or TimeoutException or OperationCanceledException) { }
        // The caller separately observes user cancellation. A market timeout retains the saved subset.
        return result;
    }
}
