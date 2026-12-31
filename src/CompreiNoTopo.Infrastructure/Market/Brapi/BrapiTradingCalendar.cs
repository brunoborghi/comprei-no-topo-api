using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The calendar of the exchange, one request a year that the provider does not count.
public sealed class BrapiTradingCalendar(BrapiClient brapi, IMemoryCache cache) : ITradingCalendar
{
    private static readonly TimeSpan Kept = TimeSpan.FromDays(7), Failed = TimeSpan.FromHours(1);

    public async Task<TradingSessions> ReadAsync(DateOnly around, CancellationToken ct)
    {
        // The session before January and the one after December are in another year.
        var asked = new[] { around.AddDays(-15).Year, around.AddDays(15).Year }.Distinct().ToArray();
        var years = new Dictionary<int, IReadOnlyDictionary<DateOnly, TimeOnly?>>();
        foreach (var (year, days) in asked.Zip(await Task.WhenAll(asked.Select(y => YearAsync(y, ct)))))
            if (days != null) years[year] = days;
        return new(years);
    }

    private async Task<IReadOnlyDictionary<DateOnly, TimeOnly?>?> YearAsync(int year, CancellationToken ct)
    {
        var key = "brapi:sessions:" + year;
        if (cache.TryGetValue(key, out IReadOnlyDictionary<DateOnly, TimeOnly?>? kept)) return kept;
        Dictionary<DateOnly, TimeOnly?>? days = null;
        try
        {
            var reply = await brapi.CalendarAsync(year, ct);
            // A year without a single holiday was not published yet.
            if (reply is { Answered: true, Value.Count: > 0 })
            {
                days = [];
                foreach (var row in reply.Value)
                {
                    if (BrapiDay.Of(row.Date) is not { } day || day.Year != year) continue;
                    if (row.Type != "partial_session") days[day] = null;
                    else if (TimeOnly.TryParseExact(row.SessionStart, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) days[day] = start;
                }
                if (days.Count == 0) days = null;
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The sessions fall back to the rule of the domain.
        }
        return cache.Store<IReadOnlyDictionary<DateOnly, TimeOnly?>?>(key, days, days == null ? Failed : Kept);
    }
}
