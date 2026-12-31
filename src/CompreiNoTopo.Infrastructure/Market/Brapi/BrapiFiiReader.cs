using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// One real estate fund, in five blocks. Each is kept with the time it was collected, so that the one that fails
/// is served as it was and asked again alone. The indicators last a day; the quarterly filings, a week.
public sealed class BrapiFiiReader(BrapiClient client, BrapiCatalog catalog, IMemoryCache cache, ISharedMarketRepository? repository = null,
    ILogger<BrapiFiiReader>? logger = null, TimeProvider? clock = null) : IRealEstateFundReader
{
    private const int MaxMonths = 60, MaxProperties = 50;
    private static readonly TimeSpan Day = TimeSpan.FromHours(24), Week = TimeSpan.FromDays(7), Retry = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    // Shared by the funds that fall in the same one, so that their number has a limit.
    private readonly SemaphoreSlim[] _gates = [.. Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1))];

    /// Without a value the provider answered that it has none.
    private sealed record Block<T>(DateTimeOffset At, T? Value) where T : class;

    private sealed record Sheet(string? Name, string? Cnpj, string? SegmentType, string? Segment, string? ManagementType, FiiIndicators Indicators);

    /// Vacancy is null only when the filing came without its date.
    private sealed record Buildings(FiiVacancy? Vacancy, IReadOnlyList<FiiProperty> Properties);

    private sealed record Fund(Block<Sheet>? Sheet, Block<IReadOnlyList<FiiMonth>>? Months, Block<Buildings>? Buildings,
        Block<IReadOnlyList<FiiVacancyPoint>>? Quarters, Block<FiiAllocations>? Allocations)
    {
        public bool Empty => Sheet?.Value is null && Buildings?.Value is null && Allocations?.Value is null &&
            Months?.Value is not { Count: > 0 } && Quarters?.Value is not { Count: > 0 };

        public bool Fresh(DateTimeOffset now) => Lasts(Sheet, Day, now) && Lasts(Months, Day, now) && Lasts(Buildings, Week, now) &&
            Lasts(Quarters, Week, now) && Lasts(Allocations, Week, now);
    }

    private sealed record Held(Fund Fund, DateTimeOffset AskAfter);

    private static bool Lasts<T>(Block<T>? block, TimeSpan life, DateTimeOffset now) where T : class => block is not null && now - block.At < life;

    public async Task<SourceReading<FiiReading>> ReadAsync(string ticker, CancellationToken ct)
    {
        var symbol = BrapiSymbols.Canonical(ticker);
        // What is stored is enough to tell the class. Only a ticker it does not have is worth a new collection.
        var listed = (await catalog.PeekAsync(ct))?.Find(symbol) ?? (await catalog.ReadAsync(ct))?.Find(symbol);
        if (listed?.SubType is { } kind && kind != "fii") return new(ReadingReasons.NotApplicable);
        var fund = await FundAsync(symbol, ct);
        return fund.Empty ? new SourceReading<FiiReading>(ReadingReasons.NotAvailable) : Reading(symbol, listed?.Name, fund);
    }

    private async Task<Fund> FundAsync(string symbol, CancellationToken ct)
    {
        var key = "brapi:fii:" + symbol;
        bool Ready(out Fund fund)
        {
            var held = cache.Get<Held>(key);
            fund = held?.Fund ?? new(null, null, null, null, null);
            var now = _clock.GetUtcNow();
            return held is not null && (now < held.AskAfter || fund.Fresh(now));
        }

        if (Ready(out var kept)) return kept;
        var gate = _gates[(uint)symbol.GetHashCode(StringComparison.Ordinal) % _gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (Ready(out kept)) return kept;
            // Another instance may have collected it.
            if (await StoredAsync(symbol, ct) is { } stored) kept = Newest(kept, stored);
            var now = _clock.GetUtcNow();
            if (!kept.Fresh(now))
            {
                var before = kept;
                kept = await CollectAsync(symbol, kept, now, ct);
                if (kept != before && !kept.Empty) await SaveAsync(symbol, now, kept);
            }
            cache.Store(key, new Held(kept, kept.Fresh(now) ? now : now + Retry), Day);
            return kept;
        }
        finally { gate.Release(); }
    }

    private static Fund Newest(Fund a, Fund b)
    {
        static Block<T>? Of<T>(Block<T>? x, Block<T>? y) where T : class => x is null || y?.At > x.At ? y : x;
        return new(Of(a.Sheet, b.Sheet), Of(a.Months, b.Months), Of(a.Buildings, b.Buildings), Of(a.Quarters, b.Quarters), Of(a.Allocations, b.Allocations));
    }

    private async Task<Fund> CollectAsync(string symbol, Fund kept, DateTimeOffset now, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var from = new DateOnly(today.Year, today.Month, 1).AddMonths(1 - MaxMonths);
        string[] asked = [symbol];

        async Task<Block<T>?> Ask<TRow, T>(Block<T>? block, TimeSpan life, Func<Task<BrapiBatch<TRow>>> ask, Func<IReadOnlyList<TRow>, T?> map) where T : class
        {
            if (Lasts(block, life, now)) return block;
            var batch = await ask();
            // The client has already recorded the route and the status.
            return batch.Failed.Count > 0 ? block : new(now, map(batch.Rows));
        }

        var sheet = Ask(kept.Sheet, Day, () => client.FiiIndicatorsAsync(asked, ct), rows => rows.Count == 0 ? null : SheetOf(rows[0]));
        var months = Ask(kept.Months, Day, () => client.FiiIndicatorsHistoryAsync(asked, from, ct), MonthsOf);
        var buildings = Ask(kept.Buildings, Week, () => client.FiiPropertiesAsync(asked, ct), rows => rows.Count == 0 ? null : BuildingsOf(rows[0]));
        var quarters = Ask(kept.Quarters, Week, () => client.FiiPropertiesHistoryAsync(asked, from, ct), QuartersOf);
        var allocations = Ask(kept.Allocations, Week, () => client.FiiPortfolioAsync(asked, ct), rows => rows.Count == 0 ? null : AllocationsOf(rows[0]));
        await Task.WhenAll(sheet, months, buildings, quarters, allocations);
        return new(await sheet, await months, await buildings, await quarters, await allocations);
    }

    private static Sheet SheetOf(BrapiFiiIndicators f) => new(f.Name, f.Cnpj, f.SegmentType, f.SegmentoAtuacao, f.TipoGestao,
        new(Date(f.AsOfDate), f.Price, f.NavPerShare, f.PriceToNav, Pct(f.DividendYield12m), Pct(f.DividendYield1m), f.TotalInvestors, Bn(f.Equity)));

    private static IReadOnlyList<FiiMonth> MonthsOf(IReadOnlyList<BrapiFiiMonth> rows) =>
        [.. rows.Select(m => (Day: Date(m.ReferenceDate), Row: m)).Where(m => m.Day is not null).DistinctBy(m => m.Day)
            .OrderBy(m => m.Day, StringComparer.Ordinal).TakeLast(MaxMonths)
            .Select(m => new FiiMonth(m.Day!, m.Row.PriceToNav, Pct(m.Row.DividendYield12m), m.Row.NavPerShare, m.Row.TotalInvestors))];

    private static IReadOnlyList<FiiVacancyPoint> QuartersOf(IReadOnlyList<BrapiFiiPropertiesQuarter> rows) =>
        [.. rows.Select(q => (Day: Date(q.ReferenceDate), Row: q)).Where(q => q.Day is not null).DistinctBy(q => q.Day)
            .OrderBy(q => q.Day, StringComparer.Ordinal).Select(q => new FiiVacancyPoint(q.Day!, Pct(q.Row.Summary?.VacancyRate)))];

    /// Null when the fund has none. A fund of paper may have some, without a rate.
    private static Buildings? BuildingsOf(BrapiFiiProperties filing)
    {
        var rows = filing.Properties ?? [];
        var count = (int)(filing.Summary?.Count ?? rows.Count);
        if (rows.Count == 0 && count == 0) return null;
        var vacancy = Date(filing.ReferenceDate) is { } day
            ? new FiiVacancy(day, Pct(filing.Summary?.VacancyRate), Pct(filing.Summary?.AverageVacancyRate), count, filing.Summary?.TotalArea) : null;
        return new(vacancy, [.. rows.OrderByDescending(p => p.RevenueShare ?? double.NegativeInfinity).Take(MaxProperties)
            .Select(p => new FiiProperty(string.IsNullOrWhiteSpace(p.Name) ? p.Confidential == true ? "Imóvel confidencial" : "Imóvel sem nome" : p.Name.Trim(),
                p.PropertyClass, p.Area, Pct(p.VacancyRate), Pct(p.DelinquencyRate), Pct(p.RevenueShare)))]);
    }

    /// The shares are of what the filing gives a value to, which leaves the buildings out.
    private static FiiAllocations? AllocationsOf(BrapiFiiPortfolio portfolio)
    {
        if (Date(portfolio.ReferenceDate) is not { } day || portfolio.Allocations is not { Count: > 0 } rows) return null;
        var total = rows.Sum(a => a.Value ?? 0);
        return new(day, [.. rows.Select(a => new FiiAllocation(a.AssetClass ?? "other", Bn(a.Value), total > 0 ? Pct(a.Value / total) : null))]);
    }

    private static FiiReading Reading(string symbol, string? listedName, Fund fund)
    {
        var sheet = fund.Sheet?.Value;
        var buildings = fund.Buildings?.Value;
        var reasons = new List<string>();
        if (fund.Buildings is { Value: null }) reasons.Add(ReadingReasons.NoProperties);
        if (sheet is null || fund.Months is null || fund.Quarters is null || fund.Allocations?.Value is null ||
            fund.Buildings is null || buildings is { Vacancy: null }) reasons.Add(ReadingReasons.NotAvailable);
        // The time of what changes every day. The filings carry a date of their own.
        DateTimeOffset?[] daily = [fund.Sheet?.At, fund.Months?.At], weekly = [fund.Buildings?.At, fund.Quarters?.At, fund.Allocations?.At];
        var at = daily.Min() ?? weekly.Min()!.Value;
        return new(symbol, sheet?.Name ?? listedName, sheet?.Cnpj, sheet?.SegmentType, sheet?.Segment, sheet?.ManagementType, "brapi",
            at.UtcDateTime.ToString("O"), reasons, sheet?.Indicators, fund.Months?.Value ?? [], buildings?.Vacancy, fund.Quarters?.Value ?? [],
            buildings?.Properties ?? [], fund.Allocations?.Value);
    }

    private static string? Date(string? instant) => BrapiDay.Of(instant)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // Without the noise the multiplication leaves in the last places.
    private static double? Pct(double? fraction) => fraction is { } f ? Math.Round(f * 100, 6) : null;

    private static double? Bn(double? reais) => reais / 1e9;

    /// Null when there is none or it cannot be read. Only the caller's cancellation throws.
    private async Task<Fund?> StoredAsync(string symbol, CancellationToken ct)
    {
        if (repository is not { IsConfigured: true }) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await repository.GetSharedListAsync("fii-" + symbol, limit.Token) is { Parts: [var body, ..] } ? JsonSerializer.Deserialize<Fund>(body) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Without the ticker, which tells what someone holds.
            logger?.LogWarning("Leitura de FII não lida do banco. {Kind}", ex.GetType().Name);
            return null;
        }
    }

    /// The caller may be gone. What was collected is worth keeping.
    private async Task SaveAsync(string symbol, DateTimeOffset at, Fund fund)
    {
        if (repository is not { IsConfigured: true }) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await repository.SaveSharedListAsync("fii-" + symbol, new(at, [JsonSerializer.Serialize(fund)]), limit.Token);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Leitura de FII não gravada. {Kind}", ex.GetType().Name);
        }
    }
}
