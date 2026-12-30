using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Services;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The instruments of B3 and the changes of trading code, collected once in each UTC day and kept in the shared store.
/// The day turns after the close of the exchange. The provider does not count these requests.
public sealed partial class BrapiCatalog(BrapiClient client, ISharedMarketRepository? repository = null,
    ILogger<BrapiCatalog>? logger = null, TimeProvider? clock = null) : ITickerRenameReader, IListedFundKindReader
{
    private const string TickersList = "tickers", RenamesList = "renames";
    private const int RowsPerPart = 1000;
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(15);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile TickerCatalog? _kept;
    private (DateTimeOffset At, IReadOnlyList<TickerRename> Rows)? _renames;
    // Ticks, so that a read without the gate is never of half a value.
    private long _askAfter, _readAfter;

    [GeneratedRegex(@"^[A-Z][A-Z0-9]{3}\d{1,2}B?F$")]
    private static partial Regex Fractional();

    public DateTimeOffset Now => _clock.GetUtcNow();
    public bool IsToday(TickerCatalog catalog) => catalog.CollectedAt.UtcDateTime.Date == Now.UtcDateTime.Date;

    /// The catalog of the day, or the last one stored when the provider does not answer. Null when there is none.
    /// Only one reader collects: the others go on with the previous one while there is one.
    public async Task<TickerCatalog?> ReadAsync(CancellationToken ct)
    {
        if (_kept is { } kept && IsToday(kept) || Before(ref _askAfter)) return _kept;
        if (_kept is null) await _gate.WaitAsync(ct);
        else if (!await _gate.WaitAsync(0, ct)) return _kept;
        try
        {
            if (_kept is { } other && IsToday(other) || Before(ref _askAfter)) return _kept;
            // Another instance may have collected it today.
            await LoadAsync(ct);
            if (_kept is { } stored && IsToday(stored)) return _kept;

            var tickers = client.TickersAsync(ct);
            var renames = client.RenamesAsync(null, ct);
            await Task.WhenAll(tickers, renames);
            var now = Now;
            if (await renames is { Answered: true, Value: { } changes })
            {
                List<TickerRename> rows = [.. changes.Select(r => new TickerRename(r.OldSymbol, r.NewSymbol,
                    BrapiDay.Of(r.EffectiveDate)?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), r.ConversionRatio))];
                _renames = (now, rows);
                await SaveAsync(RenamesList, now, rows);
            }
            if (await tickers is { Answered: true, Value: { Count: > 0 } listed })
            {
                var rows = Kept(listed);
                _kept = new(now, rows);
                await SaveAsync(TickersList, now, rows);
            }
            else
            {
                Volatile.Write(ref _askAfter, (now + Retry).UtcTicks);
                logger?.LogWarning("Catálogo da B3 não atualizado. {Outcome} {Status} {Collected}", (await tickers).Outcome, (await tickers).Status, _kept?.CollectedAt);
            }
            return _kept;
        }
        finally { _gate.Release(); }
    }

    /// What is already known, without ever asking the provider.
    public async Task<TickerCatalog?> PeekAsync(CancellationToken ct)
    {
        if (_kept is not null || repository is not { IsConfigured: true } || Before(ref _readAfter)) return _kept;
        await _gate.WaitAsync(ct);
        try
        {
            if (_kept is null && !Before(ref _readAfter)) await LoadAsync(ct);
            return _kept;
        }
        finally { _gate.Release(); }
    }

    public async Task<string?> ReadKindAsync(string ticker, CancellationToken ct) => (await PeekAsync(ct))?.Find(ticker)?.SubType;

    public async Task<TickerRenameNotice> ReadRenamesAsync(CancellationToken ct)
    {
        var known = await StoredAsync<TickerRename>(RenamesList, ct) is { } stored ? (stored.At, stored.Rows) : _renames;
        return known is not { } list ? new(null, null) : new(list.At.UtcDateTime.ToString("O"),
            [.. list.Rows.Where(r => !string.Equals(TickerSuccessions.Before(r.NewSymbol), r.OldSymbol, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.EffectiveDate, StringComparer.Ordinal).ThenBy(r => r.OldSymbol, StringComparer.Ordinal)]);
    }

    private bool Before(ref long until) => Now.UtcTicks < Volatile.Read(ref until);

    /// A fractional ticker is quoted by its own code but is not an instrument of its own.
    private static List<CatalogTicker> Kept(IReadOnlyList<BrapiTicker> listed) =>
        [.. listed.Select(t => (Symbol: t.Symbol?.Trim().ToUpperInvariant() ?? "", Row: t))
            .Where(t => MarketProxyService.IsSafeSymbol(t.Symbol) && !Fractional().IsMatch(t.Symbol))
            .DistinctBy(t => t.Symbol)
            .Select(t =>
            {
                var name = Text(t.Row.Name) ?? Text(t.Row.LongName) ?? t.Symbol;
                return new CatalogTicker(t.Symbol, name, Text(t.Row.LongName) is { } full && full != name ? full : null,
                    Text(t.Row.SubType)?.ToLowerInvariant(), Text(t.Row.B3Classification?.Sector), Text(t.Row.Sector), Text(t.Row.Isin),
                    Text(t.Row.LogoUrl), t.Row.IsActive, t.Row.Quote?.LastPrice, t.Row.Quote?.ChangePercent, t.Row.Quote?.Volume, t.Row.Quote?.MarketCap);
            })];

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task LoadAsync(CancellationToken ct)
    {
        if (await StoredAsync<CatalogTicker>(TickersList, ct) is { Rows.Count: > 0 } stored)
        {
            if (!(_kept?.CollectedAt >= stored.At)) _kept = new(stored.At, stored.Rows);
        }
        else Volatile.Write(ref _readAfter, (Now + Retry).UtcTicks);
    }

    private sealed record Stored<T>(DateTimeOffset At, IReadOnlyList<T> Rows);

    /// Null when there is none or it cannot be read. Only the caller's cancellation throws.
    private async Task<Stored<T>?> StoredAsync<T>(string name, CancellationToken ct)
    {
        if (repository is not { IsConfigured: true }) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await repository.GetSharedListAsync(name, limit.Token) is { } list
                ? new(list.CollectedAt, [.. list.Parts.SelectMany(p => JsonSerializer.Deserialize<List<T>>(p) ?? [])]) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("Lista {Name} não lida. {Kind}", name, ex.GetType().Name);
            return null;
        }
    }

    /// The caller may be gone. What was collected is worth keeping.
    private async Task SaveAsync<T>(string name, DateTimeOffset at, IReadOnlyList<T> rows)
    {
        if (repository is not { IsConfigured: true }) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            List<string> parts = rows.Count == 0 ? ["[]"] : [.. rows.Chunk(RowsPerPart).Select(p => JsonSerializer.Serialize(p))];
            await repository.SaveSharedListAsync(name, new(at, parts), limit.Token);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Lista {Name} não gravada. {Kind}", name, ex.GetType().Name);
        }
    }
}
