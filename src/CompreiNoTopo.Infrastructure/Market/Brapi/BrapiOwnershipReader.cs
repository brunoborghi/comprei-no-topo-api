using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The owners of a company and the trades of its administrators, in two blocks kept for a week in the shared store.
/// Each has the time it was collected, so that the one that fails is served as it was and asked again alone.
public sealed partial class BrapiOwnershipReader(BrapiClient client, BrapiCatalog catalog, IMemoryCache cache, ISharedMarketRepository? repository = null,
    ILogger<BrapiOwnershipReader>? logger = null, TimeProvider? clock = null) : IOwnershipReader
{
    private const int Months = 24, MaxHolders = 15, MaxPages = 10, PagesAtOnce = 3;
    private const string InsidersPartial = "insiders_partial";
    private static readonly TimeSpan Week = TimeSpan.FromDays(7), InMemory = TimeSpan.FromHours(24), Retry = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    // Shared by the companies that fall in the same one, so that their number has a limit.
    private readonly SemaphoreSlim[] _gates = [.. Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1))];

    /// The code of a share. One with 11 is a unit or a fund, and only the list of tickers tells which.
    [GeneratedRegex("^[A-Z][A-Z0-9]{3}[3-8]$")]
    private static partial Regex Share();

    internal static bool IsCompany(string symbol, string? subType) => subType is { } kind ? kind is "stock" or "unit" : Share().IsMatch(symbol);

    /// Without a value the provider answered that it has none.
    private sealed record Block<T>(DateTimeOffset At, string? CompanyName, T? Value, bool Partial = false) where T : class;

    private sealed record Company(Block<InsiderActivity>? Insiders, Block<OwnershipStructure>? Shareholders)
    {
        public bool Empty => Insiders?.Value is null && Shareholders?.Value is null;
        public bool Fresh(DateTimeOffset now) => Lasts(Insiders, now) && Lasts(Shareholders, now);
    }

    private sealed record Held(Company Company, DateTimeOffset AskAfter);

    private static bool Lasts<T>(Block<T>? block, DateTimeOffset now) where T : class => block is not null && now - block.At < Week;

    public async Task<SourceReading<OwnershipReading>> ReadAsync(string ticker, CancellationToken ct)
    {
        var symbol = BrapiSymbols.Canonical(ticker);
        // What is stored is enough to tell the class. Only a ticker it does not have is worth a new collection.
        var listed = (await catalog.PeekAsync(ct))?.Find(symbol) ?? (await catalog.ReadAsync(ct))?.Find(symbol);
        if (!IsCompany(symbol, listed?.SubType)) return new(listed?.SubType is null ? ReadingReasons.NotAvailable : ReadingReasons.NotApplicable);
        var company = await CompanyAsync(symbol, ct);
        if (company.Empty) return new(ReadingReasons.NotAvailable);

        var (insiders, owners) = (company.Insiders, company.Shareholders);
        var reasons = new List<string>();
        if (insiders?.Value is null || owners?.Value is null) reasons.Add(ReadingReasons.NotAvailable);
        if (insiders is { Value: not null, Partial: true }) reasons.Add(InsidersPartial);
        // The oldest of what is shown.
        DateTimeOffset?[] shown = [insiders?.Value is null ? null : insiders.At, owners?.Value is null ? null : owners.At];
        return new OwnershipReading(symbol, owners?.CompanyName ?? insiders?.CompanyName ?? listed?.Name, "brapi",
            shown.Min()!.Value.UtcDateTime.ToString("O"), reasons, insiders?.Value, owners?.Value);
    }

    private async Task<Company> CompanyAsync(string symbol, CancellationToken ct)
    {
        var key = "brapi:ownership:" + symbol;
        bool Ready(out Company company)
        {
            var held = cache.Get<Held>(key);
            company = held?.Company ?? new(null, null);
            var now = _clock.GetUtcNow();
            return held is not null && (now < held.AskAfter || company.Fresh(now));
        }

        if (Ready(out var kept)) return kept;
        var gate = _gates[(uint)symbol.GetHashCode(StringComparison.Ordinal) % _gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (Ready(out kept)) return kept;
            // Another instance may have collected it.
            if (await StoredAsync(symbol, ct) is { } stored) kept = new(Newest(kept.Insiders, stored.Insiders), Newest(kept.Shareholders, stored.Shareholders));
            var now = _clock.GetUtcNow();
            if (!kept.Fresh(now))
            {
                var before = kept;
                var insiders = Lasts(kept.Insiders, now) ? Task.FromResult(kept.Insiders) : InsidersAsync(symbol, now, ct);
                var owners = Lasts(kept.Shareholders, now) ? Task.FromResult(kept.Shareholders) : ShareholdersAsync(symbol, now, ct);
                await Task.WhenAll(insiders, owners);
                kept = new(Known(await insiders, before.Insiders), Known(await owners, before.Shareholders));
                if (kept != before && !kept.Empty) await SaveAsync(symbol, now, kept);
            }
            cache.Store(key, new Held(kept, kept.Fresh(now) ? now : now + Retry), InMemory);
            return kept;
        }
        finally { gate.Release(); }
    }

    private static Block<T>? Newest<T>(Block<T>? a, Block<T>? b) where T : class => a is null || b?.At > a.At ? b : a;

    /// A failure keeps what there was, and so does an answer without the company that had one.
    private static Block<T>? Known<T>(Block<T>? asked, Block<T>? before) where T : class =>
        asked is null || asked.Value is null && before?.Value is not null ? before : asked;

    /// Null when the provider did not answer every page: half of the trades must not pass for the whole.
    private async Task<Block<InsiderActivity>?> InsidersAsync(string symbol, DateTimeOffset now, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var from = new DateOnly(today.Year, today.Month, 1).AddMonths(1 - Months);
        var first = await PageAsync(1);
        if (!first.Answered) return null;
        if (first.Data is not { } company) return new(now, null, null);
        var rows = new List<BrapiInsiderTransaction?>(company.Transactions ?? []);
        var pages = company.Pagination is { HasMore: true } p ? Math.Max(2, (int)Math.Ceiling(p.Total / (double)Math.Max(1, p.Limit))) : 1;
        foreach (var batch in Enumerable.Range(2, Math.Min(pages, MaxPages) - 1).Chunk(PagesAtOnce))
            foreach (var page in await Task.WhenAll(batch.Select(PageAsync)))
            {
                if (page is not { Answered: true, Data.Transactions: { } more }) return null;
                rows.AddRange(more);
            }
        return new(now, Text(company.CompanyName), new(Date(company.LatestReportDate), MonthsOf(rows, pages > MaxPages)), pages > MaxPages);

        async Task<(bool Answered, BrapiInsiders? Data)> PageAsync(int page)
        {
            var batch = await client.InsiderTransactionsAsync([symbol], from, today, page, ct);
            return (batch.Failed.Count == 0, batch.Rows.FirstOrDefault()?.Data);
        }
    }

    /// Only shares of the company itself, bought or sold. Taking office, leaving, donations and the like are not trades.
    /// The rows come newest first: when there are more than were read, the oldest month may be cut and is left out.
    private static IReadOnlyList<InsiderMonth> MonthsOf(List<BrapiInsiderTransaction?> rows, bool cut)
    {
        var dated = rows.OfType<BrapiInsiderTransaction>().DistinctBy(t => t.Id ?? (object)t)
            .Select(t => (Month: (Date(t.TransactionDate) ?? Date(t.ReportDate))?[..7], Row: t)).Where(t => t.Month is not null).ToList();
        var oldest = cut ? dated.Min(t => t.Month) : null;
        return [.. dated.Where(t => t.Month != oldest && t.Row.CompanyRelation is null or "company" &&
                t.Row.SecurityType?.Trim().StartsWith("Ações", StringComparison.OrdinalIgnoreCase) == true)
            .Select(t => (t.Month, t.Row, Direction: DirectionOf(t.Row.MovementType))).Where(t => t.Direction is not null)
            .GroupBy(t => (t.Month, Group: Text(t.Row.RoleGroup) ?? "unknown", t.Direction))
            .OrderBy(g => g.Key.Month, StringComparer.Ordinal).ThenBy(g => g.Key.Group, StringComparer.Ordinal).ThenBy(g => g.Key.Direction, StringComparer.Ordinal)
            .Select(g => new InsiderMonth(g.Key.Month!, g.Key.Group, g.Key.Direction!, Sum(g.Select(t => t.Row.Quantity)), Sum(g.Select(t => VolumeOf(t.Row)))))];
    }

    private static string? DirectionOf(string? movement) => movement?.Trim() switch
    {
        { } m when m.StartsWith("Compra", StringComparison.OrdinalIgnoreCase) => "credit",
        { } m when m.StartsWith("Venda", StringComparison.OrdinalIgnoreCase) => "debit",
        _ => null
    };

    /// The source writes zero as the volume of a trade whose price it was not told.
    private static string? VolumeOf(BrapiInsiderTransaction trade) =>
        BrapiNumber.Of(trade.Volume) == 0 && BrapiNumber.Of(trade.Quantity) != 0 ? null : trade.Volume;

    /// One number that cannot be read leaves the sum absent: without it the total would look smaller than it is.
    private static double? Sum(IEnumerable<string?> numbers)
    {
        var read = numbers.Select(BrapiNumber.Of).ToList();
        return read.Contains(null) ? null : Math.Round(read.Sum(n => (double)n!.Value), 4);
    }

    private async Task<Block<OwnershipStructure>?> ShareholdersAsync(string symbol, DateTimeOffset now, CancellationToken ct)
    {
        var batch = await client.ShareholdersAsync([symbol], ct);
        if (batch.Failed.Count > 0) return null;
        if (batch.Rows.FirstOrDefault()?.Data is not { } data) return new(now, null, null);
        var holders = (data.Shareholders ?? []).Where(h => Text(h?.Name) is not null).OrderByDescending(h => h.TotalPercent ?? double.NegativeInfinity).Take(MaxHolders)
            .Select(h => new OwnershipHolder(h.Name!.Trim(), Text(h.Kind), h.IsController, h.TotalPercent, h.CommonPercent, h.PreferredPercent));
        return new(now, Text(data.CompanyName), new(Date(data.Filing?.ReferenceDate), data.FreeFloat?.TotalPercent, [.. holders],
            data.HolderCounts is { } c ? new(c.Individuals, c.Companies, c.Institutions) : null));
    }

    private static string? Date(string? instant) => BrapiDay.Of(instant)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// Null when there is none or it cannot be read. Only the caller's cancellation throws. No log has the ticker: it tells what someone holds.
    private async Task<Company?> StoredAsync(string symbol, CancellationToken ct)
    {
        if (repository is not { IsConfigured: true }) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await repository.GetSharedListAsync("ownership-" + symbol, limit.Token) is { Parts: [var body, ..] } ? JsonSerializer.Deserialize<Company>(body) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("Acionistas e administradores não lidos do banco. {Kind}", ex.GetType().Name);
            return null;
        }
    }

    /// The caller may be gone. What was collected is worth keeping.
    private async Task SaveAsync(string symbol, DateTimeOffset at, Company company)
    {
        if (repository is not { IsConfigured: true }) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await repository.SaveSharedListAsync("ownership-" + symbol, new(at, [JsonSerializer.Serialize(company)]), limit.Token);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Acionistas e administradores não gravados. {Kind}", ex.GetType().Name);
        }
    }
}
