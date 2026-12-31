using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// What a fund holds, kept for a month in the store every instance and every holder shares. Only the code of the fund leaves.
/// When the provider does not answer, the last composition still serves, with the date it has.
public sealed class BrapiHoldingsReader(BrapiClient client, IMemoryCache cache, ISharedMarketRepository? repository = null,
    ILogger<BrapiHoldingsReader>? logger = null, TimeProvider? clock = null) : IFundHoldingsReader
{
    private const int RowsPerPart = 1000, MaxPages = 25, PagesAtOnce = 4;
    // Below this part of the fund, in percentage points, a row keeps its weight and loses its name.
    private const double Dust = 0.01;
    private static readonly TimeSpan Fresh = TimeSpan.FromDays(30), Unknown = TimeSpan.FromDays(7), InMemory = TimeSpan.FromHours(24),
        Retry = TimeSpan.FromMinutes(5), RetryPages = TimeSpan.FromHours(6);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    // One reader of each fund at a time, and four funds in all: the prices share the requests in flight.
    private readonly SemaphoreSlim[] _gates = [.. Enumerable.Range(0, 4).Select(_ => new SemaphoreSlim(1, 1))];

    private sealed record Kept(FundComposition? Composition, DateTimeOffset Until);

    public async Task<FundComposition?> ReadAsync(string symbol, CancellationToken ct)
    {
        var code = BrapiSymbols.Canonical(symbol);
        if (!MarketProxyService.IsSafeSymbol(code)) return null;
        var key = "holdings:" + code;
        if (InHand() is { } known) return known.Composition;
        var gate = _gates[(uint)StringComparer.Ordinal.GetHashCode(code) % _gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (InHand() is { } other) return other.Composition;
            var (composition, wait) = await LoadAsync(code, ct);
            cache.Store(key, new Kept(composition, _clock.GetUtcNow() + wait), wait);
            return composition;
        }
        finally { gate.Release(); }

        Kept? InHand() => cache.TryGetValue(key, out Kept? kept) && kept!.Until > _clock.GetUtcNow() ? kept : null;
    }

    /// The composition and for how long this process may go on with it. One without rows is a fund the provider does not know.
    private async Task<(FundComposition? Composition, TimeSpan Wait)> LoadAsync(string code, CancellationToken ct)
    {
        var name = "holdings-" + code;
        var stored = await StoredAsync(name, ct);
        var known = stored?.Composition is { Holdings.Count: > 0 } composition ? composition : null;
        if (stored is { } list && list.At + (known is null ? Unknown : Fresh) - _clock.GetUtcNow() is var left && left > TimeSpan.Zero)
            return (known, left < InMemory ? left : InMemory);

        var (failed, asked) = await AskAsync(code, ct);
        if (failed is { } wait) return (known, wait);
        // A fund that left the source does not erase what was known of it.
        if (asked is null && known is not null) return (known, InMemory);
        await SaveAsync(name, asked ?? new(code, null, []));
        return (asked, InMemory);
    }

    /// Every page or none: half a composition must not pass for the whole. Failed is how long to wait before asking again,
    /// longer once the first page came: a large fund has more than twenty, and all of them are asked again.
    private async Task<(TimeSpan? Failed, FundComposition? Composition)> AskAsync(string code, CancellationToken ct)
    {
        var first = await PageAsync(1);
        if (!first.Answered) return (Retry, null);
        if (first.Fund is not { Holdings.Count: > 0 } fund) return (null, null);
        var rows = new List<BrapiHolding>(fund.Holdings);
        // Beyond the last page read, the weight that is missing shows in the sum.
        var pages = fund.Pagination is { } p ? Math.Min(MaxPages, Math.Max(p.TotalPages, p.HasNextPage ? 2 : 1)) : 1;
        foreach (var batch in Enumerable.Range(2, pages - 1).Chunk(PagesAtOnce))
            foreach (var page in await Task.WhenAll(batch.Select(PageAsync)))
            {
                if (page is not { Answered: true, Fund.Holdings: { } more }) return (RetryPages, null);
                rows.AddRange(more);
            }
        return (null, new(code, BrapiDay.Of(fund.ReferenceDate)?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            Compact(rows, fund.Summary?.Countries)));

        async Task<(bool Answered, BrapiFundComposition? Fund)> PageAsync(int page)
        {
            var reply = await client.FundHoldingsAsync(code, page, ct);
            var funds = reply.Value ?? [];
            return (reply.Answered, funds.FirstOrDefault(f => BrapiSymbols.Canonical(f.Symbol) == code) ?? (funds.Count == 1 ? funds[0] : null));
        }
    }

    private static List<FundHolding> Compact(List<BrapiHolding> rows, IReadOnlyList<BrapiCompositionCountry>? countries)
    {
        var names = (countries ?? []).Where(c => Text(c.Country) is not null && Text(c.CountryName) is not null)
            .DistinctBy(c => c.Country!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(c => c.Country!.Trim(), c => c.CountryName!.Trim(), StringComparer.OrdinalIgnoreCase);
        (names["BR"], names["US"]) = ("Brasil", "Estados Unidos");
        // A row without a weight cannot be counted. The sum tells that it is missing.
        var read = rows.Where(r => r is { WeightPercent: { } weight } && weight != 0 && double.IsFinite(weight)).Select(r => new FundHolding(
            Text(r.Symbol)?.ToUpperInvariant(), Text(r.Name),
            // A fund still in the list, a receipt of a foreign ETF included, is one the provider did not open.
            r.Node?.Kind is "localFund" or "foreignFund" or "etfBdr" ? "fund" : Text(r.AssetClass) ?? "unknown",
            Text(r.Country) is { } country ? names.GetValueOrDefault(country, country) : null, Text(r.Sector), r.WeightPercent!.Value)).ToList();
        return [.. read.Where(r => Math.Abs(r.WeightPct) >= Dust),
            .. read.Where(r => Math.Abs(r.WeightPct) < Dust).GroupBy(r => (r.AssetClass, r.Country, r.Sector))
                .Select(g => new FundHolding(null, null, g.Key.AssetClass, g.Key.Country, g.Key.Sector, g.Sum(r => r.WeightPct)))];
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// Null when there is none or it cannot be read. Only the caller's cancellation throws. No log has the code: it tells what someone holds.
    private async Task<(DateTimeOffset At, FundComposition Composition)?> StoredAsync(string name, CancellationToken ct)
    {
        if (repository is not { IsConfigured: true }) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (await repository.GetSharedListAsync(name, limit.Token) is not { } list) return null;
            var parts = list.Parts.SelectMany(p => JsonSerializer.Deserialize<List<FundComposition>>(p) ?? []).ToList();
            return parts.Count == 0 ? null : (list.CollectedAt, parts[0] with { Holdings = [.. parts.SelectMany(p => p.Holdings)] });
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("Composição guardada não lida. {Kind}", ex.GetType().Name);
            return null;
        }
    }

    /// The caller may be gone. What was collected is worth keeping.
    private async Task SaveAsync(string name, FundComposition composition)
    {
        if (repository is not { IsConfigured: true }) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            List<string> parts = composition.Holdings.Count == 0 ? [JsonSerializer.Serialize(new[] { composition })]
                : [.. composition.Holdings.Chunk(RowsPerPart).Select(rows => JsonSerializer.Serialize(new[] { composition with { Holdings = rows } }))];
            await repository.SaveSharedListAsync(name, new(_clock.GetUtcNow(), parts), limit.Token);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Composição não gravada. {Kind}", ex.GetType().Name);
        }
    }
}

/// The classification of B3, from the stored catalog. The provider names the sectors in English, in a list of its own.
public sealed class BrapiSectorReader(BrapiCatalog catalog) : IListedSectorReader
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Commercial Services"] = "Bens Industriais",
        ["Communications"] = "Comunicações",
        ["Consumer Durables"] = "Consumo Cíclico",
        ["Consumer Non-Durables"] = "Consumo não Cíclico",
        ["Consumer Services"] = "Consumo Cíclico",
        ["Distribution Services"] = "Consumo não Cíclico",
        ["Electronic Technology"] = "Tecnologia da Informação",
        ["Energy Minerals"] = "Petróleo, Gás e Biocombustíveis",
        ["Finance"] = "Financeiro",
        ["Health Services"] = "Saúde",
        ["Health Technology"] = "Saúde",
        ["Industrial Services"] = "Bens Industriais",
        ["Miscellaneous"] = "Outros",
        ["Non-Energy Minerals"] = "Materiais Básicos",
        ["Process Industries"] = "Materiais Básicos",
        ["Producer Manufacturing"] = "Bens Industriais",
        ["Retail Trade"] = "Consumo Cíclico",
        ["Technology Services"] = "Tecnologia da Informação",
        ["Transportation"] = "Bens Industriais",
        ["Utilities"] = "Utilidade Pública"
    };

    public async Task<string?> ReadSectorAsync(string? symbol, string? sourceSector, CancellationToken ct)
    {
        var row = string.IsNullOrWhiteSpace(symbol) ? null : (await catalog.PeekAsync(ct))?.Find(symbol);
        return row?.Sector ?? ((sourceSector ?? row?.SourceSector) is { } source ? Names.GetValueOrDefault(source.Trim(), source.Trim()) : null);
    }
}
