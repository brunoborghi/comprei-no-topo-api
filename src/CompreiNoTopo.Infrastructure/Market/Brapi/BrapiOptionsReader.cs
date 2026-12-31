using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The options of an asset, at the end of the day. Two requests for the asset and two for each expiration someone opens,
/// never one for each series, and no more until the next session closes. Nothing here is calculated: only what the provider tells.
public sealed class BrapiOptionsReader(BrapiClient client, IMemoryCache cache, ISharedMarketRepository? repository = null,
    ILogger<BrapiOptionsReader>? logger = null, TimeProvider? clock = null) : IOptionsReader
{
    /// The most the provider answers of the analytics of an expiration.
    private const int AnalyticsLimit = 500;
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(15), InMemory = TimeSpan.FromDays(1);
    private static readonly TimeOnly Published = new(21, 30), Noon = new(12, 0);
    private static readonly TimeZoneInfo Brasilia = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    // Shared by the readings that fall in the same one, so that their number has a limit.
    private readonly SemaphoreSlim[] _gates = [.. Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1))];

    /// Without a value the provider answered that it has none.
    private sealed record Block<T>(DateTimeOffset At, DateTimeOffset Until, T? Value) where T : class;

    private sealed record Summary(Block<IReadOnlyList<string>>? Expirations, Block<OptionVolatilityRank>? Rank);

    private sealed record Prices(string? Date, IReadOnlyList<BrapiOptionSeries> Series);

    private sealed record Greeks(string? Date, IReadOnlyList<BrapiOptionGreeks> Series);

    private sealed record Grid(Block<Prices>? Prices, Block<Greeks>? Greeks);

    private sealed record Held<T>(T Value, DateTimeOffset AskAfter);

    public async Task<SourceReading<OptionsReading>> ReadAsync(string ticker, CancellationToken ct)
    {
        var symbol = BrapiSymbols.Canonical(ticker);
        var summary = await SummaryAsync(symbol, ct);
        if (summary.Expirations is not { Value: { } listed } expirations) return new(ReadingReasons.NotAvailable);
        var open = Open(listed);
        var rank = summary.Rank?.Value;
        string[] reasons = open.Count == 0 ? [ReadingReasons.NoOptions] : rank is null ? [ReadingReasons.NotAvailable] : [];
        var at = summary.Rank is { } r && r.At < expirations.At ? r.At : expirations.At;
        return new OptionsReading(symbol, rank?.Date, null, "brapi", Text(at), reasons, open, rank);
    }

    public async Task<SourceReading<OptionChainReading>> ReadChainAsync(string ticker, DateOnly expiration, string? side, CancellationToken ct)
    {
        var symbol = BrapiSymbols.Canonical(ticker);
        // An expiration the asset does not have is never asked: any date would be a request.
        if ((await SummaryAsync(symbol, ct)).Expirations?.Value is not { } listed) return new(ReadingReasons.NotAvailable);
        var open = Open(listed);
        if (open.Count == 0) return new(ReadingReasons.NotApplicable);
        var day = Text(expiration);
        if (!open.Contains(day)) return new(ReadingReasons.NotAvailable);

        var grid = await KeptAsync($"options-{symbol}-{day}", new Grid(null, null), Fresh, (kept, now) => CollectAsync(symbol, expiration, kept, now, ct), ct);
        return grid.Prices is { Value: { Series.Count: > 0 } prices } block
            ? Reading(symbol, day, side, block.At, prices, grid.Greeks?.Value) : new SourceReading<OptionChainReading>(ReadingReasons.NotAvailable);
    }

    // What the asset has

    private Task<Summary> SummaryAsync(string symbol, CancellationToken ct) =>
        KeptAsync("options-" + symbol, new Summary(null, null), Fresh, (kept, now) => CollectAsync(symbol, kept, now, ct), ct);

    private static bool Fresh(Summary s, DateTimeOffset now) => Lasts(s.Expirations, now) && (s.Expirations!.Value is { Count: 0 } || Lasts(s.Rank, now));

    private async Task<Summary> CollectAsync(string symbol, Summary kept, DateTimeOffset now, CancellationToken ct)
    {
        var expirations = kept.Expirations;
        if (!Lasts(expirations, now) && await client.OptionExpirationsAsync(symbol, ct) is { Answered: true, Value.Expirations: { } days })
            expirations = new(now, NextClose(now), [.. days.Select(BrapiDay.Of).OfType<DateOnly>().Distinct().Order().Select(Text)]);
        // Without expirations there is no volatility to ask for.
        if (expirations?.Value is not { Count: > 0 }) return new(expirations, null);
        var rank = kept.Rank;
        if (!Lasts(rank, now) && await client.IvRankAsync(symbol, ct) is { Answered: true, Value: { } rows })
        {
            var value = RankOf(rows.FirstOrDefault(r => r is not null && (r.Underlying is null || BrapiSymbols.Canonical(r.Underlying) == symbol)));
            rank = new(now, Until(now, value?.Date), value);
        }
        return new(expirations, rank);
    }

    private static OptionVolatilityRank? RankOf(BrapiIvRank? r) =>
        r is null || r.Iv is null && r.IvRank is null && r.IvPercentile is null ? null
            : new(BrapiDay.Of(r.Date) is { } day ? Text(day) : null, Pct(r.Iv > 0 ? r.Iv : null), Pct(r.IvRank), Pct(r.IvPercentile), r.WindowDays);

    /// The list may be of yesterday, and what expired since then is no longer an option.
    private List<string> Open(IReadOnlyList<string> listed)
    {
        var today = Text(DateOnly.FromDateTime(Local(_clock.GetUtcNow())));
        return [.. listed.Where(d => string.CompareOrdinal(d, today) >= 0)];
    }

    // The series of an expiration

    private static bool Fresh(Grid g, DateTimeOffset now) => Lasts(g.Prices, now) && Lasts(g.Greeks, now);

    private async Task<Grid> CollectAsync(string symbol, DateOnly expiration, Grid kept, DateTimeOffset now, CancellationToken ct)
    {
        // The prices are there and only the analytics failed: it is the only one asked again, of the same session.
        var prices = Lasts(kept.Prices, now) ? kept.Prices : null;
        var asked = await client.OptionAnalyticsAsync(symbol, expiration, BrapiDay.Of(prices?.Value?.Date), ct);
        Block<Greeks>? greeks = null;
        if (asked is { Answered: true, Value: { Analytics: { } rows } analytics })
        {
            var date = BrapiDay.Of(analytics.Date) is { } day ? Text(day) : null;
            greeks = new(now, Until(now, date), new(date, [.. rows.Where(r => !string.IsNullOrWhiteSpace(r?.Symbol)).DistinctBy(r => r.Symbol)]));
        }
        if (prices is not null) return new(prices, greeks);

        // The analytics may be a session behind the prices. Its date is the one both have.
        var session = greeks?.Value is { Series.Count: > 0 } found ? BrapiDay.Of(found.Date) : null;
        if (await client.OptionChainAsync(symbol, expiration, session, ct) is not { Answered: true, Value: { Series: { } series } chain }) return kept;
        var of = BrapiDay.Of(chain.Date) is { } traded ? Text(traded) : null;
        return new(new(now, Until(now, of), new(of, [.. series.Where(s => !string.IsNullOrWhiteSpace(s?.Symbol)).DistinctBy(s => s.Symbol)])), greeks);
    }

    private static OptionChainReading Reading(string symbol, string expiration, string? side, DateTimeOffset at, Prices prices, Greeks? greeks)
    {
        // Two sessions are never joined.
        var same = greeks is { Series.Count: > 0 } && greeks.Date == prices.Date ? greeks.Series : [];
        var known = same.ToDictionary(g => g.Symbol, StringComparer.Ordinal);
        var series = prices.Series.Select(s => (Row: s, Side: s.Side?.Trim().ToLowerInvariant())).Where(s => s.Side is "call" or "put")
            .Select(s => Series(s.Row, s.Side!, known.GetValueOrDefault(s.Row.Symbol)))
            .OrderBy(s => s.Strike ?? double.MaxValue).ThenBy(s => s.Side, StringComparer.Ordinal).ThenBy(s => s.Symbol, StringComparer.Ordinal).ToList();
        string[] reasons = same.Count == 0 || same.Count >= AnalyticsLimit && series.Count > same.Count ? [ReadingReasons.NotAvailable] : [];
        return new(symbol, expiration, prices.Date, same.Select(g => g.UnderlyingPrice).FirstOrDefault(p => p > 0), "brapi", Text(at), reasons,
            side is null ? series : [.. series.Where(s => s.Side == side)]);
    }

    /// The provider repeats, in the session asked, the last trade of a series that did not trade in it. The analytics has only the ones
    /// that did: of the others the open contracts are of the day and the trade is not, and the answer has nowhere to say of when it is.
    private static OptionSeries Series(BrapiOptionSeries s, string side, BrapiOptionGreeks? g)
    {
        var traded = g is not null;
        var greeks = g is { NullReason: null } ? g : null;
        return new(s.Symbol, side, s.OptionStyle?.Trim().ToLowerInvariant(), s.Strike, traded ? Positive(s.Close) : null, traded ? Positive(s.Bid) : null,
            traded ? Positive(s.Ask) : null, traded ? s.Trades : null, traded ? s.Volume : null, s.OpenInterest ?? g?.OpenInterest,
            Pct(Positive(greeks?.ImpliedVolatility)), greeks?.Delta, greeks?.Gamma, greeks?.Theta, greeks?.Vega);
    }

    private static double? Positive(double? value) => value > 0 ? value : null;

    // Without the noise the multiplication leaves in the last places.
    private static double? Pct(double? fraction) => fraction is { } f ? Math.Round(f * 100, 6) : null;

    // For how long

    private static bool Lasts<T>(Block<T>? block, DateTimeOffset now) where T : class => block is not null && now < block.Until;

    private static DateTime Local(DateTimeOffset now) => TimeZoneInfo.ConvertTime(now, Brasilia).DateTime;

    private static DateTimeOffset Instant(DateOnly day, TimeOnly hour) => new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(hour), Brasilia), TimeSpan.Zero);

    /// When the provider has the next session. A holiday only of the exchange counts as a session: it costs a collection, never a wrong date.
    private static DateTimeOffset NextClose(DateTimeOffset now)
    {
        var local = Local(now);
        var day = DateOnly.FromDateTime(local);
        if (TimeOnly.FromDateTime(local) >= Published) day = day.AddDays(1);
        while (!FixedIncomeYieldEngine.IsBusinessDay(day)) day = day.AddDays(1);
        return Instant(day, Published);
    }

    /// The next close or, when the provider is still behind the last one, noon: two collections a day at the most.
    private static DateTimeOffset Until(DateTimeOffset now, string? session)
    {
        var next = NextClose(now);
        var local = Local(now);
        var last = DateOnly.FromDateTime(local);
        if (TimeOnly.FromDateTime(local) < Published) last = last.AddDays(-1);
        while (!FixedIncomeYieldEngine.IsBusinessDay(last)) last = last.AddDays(-1);
        if (session is not null && string.CompareOrdinal(session, Text(last)) >= 0) return next;
        var noon = Instant(DateOnly.FromDateTime(local).AddDays(TimeOnly.FromDateTime(local) >= Noon ? 1 : 0), Noon);
        return noon < next ? noon : next;
    }

    private static string Text(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Text(DateTimeOffset at) => at.UtcDateTime.ToString("O");

    // Where it is kept: in this process and, for the others, in the shared list

    private async Task<T> KeptAsync<T>(string name, T none, Func<T, DateTimeOffset, bool> fresh, Func<T, DateTimeOffset, Task<T>> collect, CancellationToken ct)
        where T : class
    {
        var key = "brapi:" + name;
        bool Ready(out T value)
        {
            var held = cache.Get<Held<T>>(key);
            value = held?.Value ?? none;
            var now = _clock.GetUtcNow();
            return held is not null && (now < held.AskAfter || fresh(value, now));
        }

        if (Ready(out var kept)) return kept;
        var gate = _gates[(uint)name.GetHashCode(StringComparison.Ordinal) % _gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (Ready(out kept)) return kept;
            var now = _clock.GetUtcNow();
            // Another instance may have collected it.
            if (await StoredAsync<T>(name, ct) is { } stored && (kept == none || fresh(stored, now))) kept = stored;
            if (!fresh(kept, now))
            {
                var before = kept;
                kept = await collect(kept, now);
                if (kept != before) await SaveAsync(name, now, kept);
            }
            cache.Store(key, new Held<T>(kept, fresh(kept, now) ? now : now + Retry), InMemory);
            return kept;
        }
        finally { gate.Release(); }
    }

    /// Null when there is none or it cannot be read. Only the caller's cancellation throws. No log has the ticker: it tells what someone holds.
    private async Task<T?> StoredAsync<T>(string name, CancellationToken ct) where T : class
    {
        if (repository is not { IsConfigured: true }) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await repository.GetSharedListAsync(name, limit.Token) is { Parts: [var body, ..] } ? JsonSerializer.Deserialize<T>(body) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("Opções não lidas do banco. {Kind}", ex.GetType().Name);
            return null;
        }
    }

    /// The caller may be gone. What was collected is worth keeping.
    private async Task SaveAsync<T>(string name, DateTimeOffset at, T value) where T : class
    {
        if (repository is not { IsConfigured: true }) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await repository.SaveSharedListAsync(name, new(at, [JsonSerializer.Serialize(value)]), limit.Token);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Opções não gravadas. {Kind}", ex.GetType().Name);
        }
    }
}
