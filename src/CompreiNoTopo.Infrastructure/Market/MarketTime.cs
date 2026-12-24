using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
namespace CompreiNoTopo.Infrastructure.Market;

public sealed partial class MarketProxyService
{
    public static double? Change(double? price, double? basis) => price > 0 && basis > 0
        ? Math.Round((price.Value / basis.Value - 1) * 100, 2) : null;
    public static MarketClock Clock(JsonElement meta, string source, string collected, double? previous)
    {
        DateTimeOffset? trade = null;
        if (meta.TryGetProperty("regularMarketTime", out var time))
        {
            if (time.ValueKind == JsonValueKind.Number && time.TryGetInt64(out var unix) && unix is > 0 and < 253402300800)
                trade = DateTimeOffset.FromUnixTimeSeconds(unix);
            if (time.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp))
                trade = stamp.ToUniversalTime();
        }
        var zone = GetString(meta, "exchangeTimezoneName");
        var session = GetString(meta, "marketState")?.ToUpperInvariant() ?? "unknown";
        // Yahoo chart may provide the session boundaries instead of marketState.
        if (session == "unknown" && DateTimeOffset.TryParse(collected, out var at)
            && meta.TryGetProperty("currentTradingPeriod", out var periods) && periods.ValueKind == JsonValueKind.Object
            && periods.TryGetProperty("regular", out var period) && period.ValueKind == JsonValueKind.Object
            && period.TryGetProperty("start", out var start) && start.ValueKind == JsonValueKind.Number && start.TryGetInt64(out var open)
            && period.TryGetProperty("end", out var end) && end.ValueKind == JsonValueKind.Number && end.TryGetInt64(out var close)
            && open < close)
        {
            session = at.ToUnixTimeSeconds() < open ? "PRE" : at.ToUnixTimeSeconds() >= close ? "CLOSED" : "REGULAR";
            if (trade?.ToUnixTimeSeconds() < open && session == "REGULAR") session = "unknown";
        }
        var eligible = source is "yahoo" or "brapi" && trade.HasValue && DateTimeOffset.TryParse(collected, out var fetch)
            && trade <= fetch && fetch - trade.Value <= TimeSpan.FromHours(24) && session == "REGULAR";
        return new(source, trade?.ToString("O"), zone, session, collected, previous > 0 ? previous : null, eligible);
    }
    private static LiveQuoteEntry Stamp(LiveQuoteEntry quote, JsonElement meta)
    {
        var basis = GetNullableDouble(meta, "regularMarketPreviousClose") ?? GetNullableDouble(meta, "previousClose");
        return quote with { ChangePct = Change(quote.Price, basis), Clock = Clock(meta, quote.Source, quote.UpdatedAt, basis) };
    }
    private static CandleResponsePayload Stamp(CandleResponsePayload series, JsonElement meta, string source)
    {
        var basis = GetNullableDouble(meta, "regularMarketPreviousClose") ?? GetNullableDouble(meta, "previousClose");
        var current = GetNullableDouble(meta, "regularMarketPrice");
        var clock = Clock(meta, source, series.FetchedAt, basis);
        return series with
        {
            PreviousClose = clock.PreviousClose,
            RegularMarketPrice = current > 0 ? current : null,
            ChangePct = Change(current, basis),
            Clock = clock,
            SeriesChangePct = Change(series.Bars.LastOrDefault()?.Close, series.Bars.FirstOrDefault()?.Close)
        };
    }
}
