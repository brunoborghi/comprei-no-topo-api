using System.Globalization;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Settings;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// Answered: at least one batch came. Complete: all of them did. No news in a complete reading means that there is none.
public sealed record BrapiNewsReading(IReadOnlyList<NewsItemDto> Items, bool Answered, bool Complete, bool Cached);

/// The news of the main source as items of the feed. Each batch of tickers is kept for market.newsSeconds, only in this process:
/// together they tell what someone holds.
public sealed partial class BrapiNewsReader(BrapiClient client, BrapiCatalog catalog, IMemoryCache cache,
    ILogger<BrapiNewsReader>? logger = null, TimeProvider? clock = null, ISettings? settings = null)
{
    private const string Market = "market";
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(5);
    private static readonly string[] Sentiments = ["positive", "negative", "neutral", "mixed"];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ISettings _settings = settings ?? DefaultSettings.Instance;
    // Shared by the batches that fall in the same one, so that their number has a limit.
    private readonly SemaphoreSlim[] _gates = [.. Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1))];

    /// The time of the whole reading. The app gives up when the answer does not begin in 8 s.
    internal TimeSpan Limit { get; init; } = TimeSpan.FromSeconds(5);

    [GeneratedRegex(@"^[A-Z][A-Z0-9]{3}\d{1,2}$")]
    private static partial Regex B3Ticker();

    /// Without rows the source did not answer, and is not asked again before Until.
    private sealed record Held(DateTimeOffset At, DateTimeOffset Until, IReadOnlyList<BrapiNews>? Rows);

    /// The days are UTC, as in the feed. Without a ticker of B3 the news are the ones of the market.
    /// Only the caller's cancellation throws.
    public async Task<BrapiNewsReading> ReadAsync(IReadOnlyList<string> tickers, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try
        {
            // A ticker the exchange does not list could have its whole batch refused.
            var listed = tickers.Count == 0 ? null : await catalog.PeekAsync(limit.Token);
            string[] asked = [.. tickers.Select(BrapiSymbols.Canonical).Where(t => listed is null ? B3Ticker().IsMatch(t) : listed.Find(t) is not null)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            // The days of the provider are of Brasília, where the UTC day begins the evening before.
            var start = from > DateOnly.MinValue ? from.Value.AddDays(-1) : from;
            var lots = asked.Length == 0 ? [[]] : BrapiBatcher.Split(asked);
            var read = await Task.WhenAll(lots.Select(lot => LotAsync(lot, start, to, limit.Token, ct)));
            var set = asked.ToHashSet(StringComparer.Ordinal);
            var items = read.SelectMany(r => (r.Held?.Rows ?? []).Select(n => ItemOf(n, r.Held!.At, set))).OfType<NewsItemDto>().DistinctBy(n => n.Id).ToList();
            return new(items, read.Any(r => r.Held?.Rows is not null), read.All(r => r.Held?.Rows is not null), read.All(r => r.Cached));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("Notícias da BRAPI não lidas. {Kind}", ex.GetType().Name);
            return new([], false, false, false);
        }
    }

    private async Task<(Held? Held, bool Cached)> LotAsync(string[] lot, DateOnly? from, DateOnly? to, CancellationToken limit, CancellationToken caller)
    {
        var key = $"brapi:news:{(lot.Length == 0 ? Market : string.Join(',', lot))}:{from:yyyy-MM-dd}:{to:yyyy-MM-dd}";
        Held? Ready() => cache.TryGetValue(key, out Held? held) && _clock.GetUtcNow() < held!.Until ? held : null;

        if (Ready() is { } known) return (known, true);
        var gate = _gates[(uint)key.GetHashCode(StringComparison.Ordinal) % _gates.Length];
        var entered = false;
        try
        {
            await gate.WaitAsync(limit);
            entered = true;
            if (Ready() is { } other) return (other, true);
            return (Keep(await AskAsync(lot, from, to, limit)), false);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            // Whoever only waited says nothing of the source.
            return (entered ? Keep(null) : null, false);
        }
        finally { if (entered) gate.Release(); }

        Held Keep(IReadOnlyList<BrapiNews>? rows)
        {
            var now = _clock.GetUtcNow();
            var life = rows is null ? Retry : _settings.Seconds("market.newsSeconds");
            return cache.Store(key, new Held(now, now + life, rows), life);
        }
    }

    /// The client has already recorded the route and the status of a failure.
    private async Task<IReadOnlyList<BrapiNews>?> AskAsync(string[] lot, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (lot.Length == 0) return (await client.MarketNewsAsync(from, to, ct)) is { Answered: true, Value: { } market } ? market : null;
        var batch = await client.NewsAsync(lot, from, to, ct);
        return batch.Failed.Count > 0 ? null : batch.Rows;
    }

    /// Null when there is no title. The text comes from an AI, and only the fields of the contract go on.
    private static NewsItemDto? ItemOf(BrapiNews? story, DateTimeOffset at, HashSet<string> asked)
    {
        if (Text(story?.Title) is not { } title) return null;
        var sources = (story!.Sources ?? []).Select(SourceOf).OfType<NewsSource>().ToArray();
        // The publisher and the address are always of the same source.
        var first = sources.FirstOrDefault(s => s.Url is not null) ?? sources.FirstOrDefault();
        // The other class of the company goes only when it is one of the asked.
        List<string> related = [.. (story.Assets ?? []).Where(a => a is not null)
            .SelectMany(a => (a.Tickers ?? []).Select(BrapiSymbols.Canonical).Where(asked.Contains).Append(BrapiSymbols.Canonical(a.Ticker)))
            .Where(MarketSymbols.IsSafeSymbol).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        var type = Known(story.EventType, NewsEventTypes.All);
        var points = (story.KeyPoints ?? []).Select(Text).OfType<string>().ToArray();
        var item = new NewsItemDto("", title, first?.Name ?? "BRAPI", first?.Url, Instant(story.PublishedAt),
            related.Exists(asked.Contains) ? "Carteira" : type == "macro" ? "Macro" : "Brasil / B3", related, "brapi")
        {
            CollectedAt = at,
            EventType = type,
            Sentiment = Known(story.Sentiment?.Label, Sentiments) is { } label ? new(label, story.Sentiment!.Score is >= -1 and <= 1 and var score ? score : null) : null,
            Importance = story.Importance is >= 1 and <= 5 and var importance ? importance : null,
            Summary = Text(story.Summary),
            KeyPoints = points.Length > 0 ? points : null,
            Sources = sources.Length > 0 ? sources : null,
            Generated = true
        };
        // Two stories may cite the same article first, so the address does not tell one from the other.
        return Text(story.Id) is { } id ? item with { Id = "brapi-" + id } : NewsAndLogoService.Identify(item);
    }

    private static NewsSource? SourceOf(BrapiNewsSource? source)
    {
        var url = NewsAndLogoService.Canonical(source?.Url);
        return (Text(source?.Name) ?? (url is null ? null : new Uri(url).Host)) is { } name ? new(name, url, Instant(source!.PublishedAt)) : null;
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Known(string? value, IReadOnlyList<string> list) => Text(value)?.ToLowerInvariant() is { } clean && list.Contains(clean) ? clean : null;

    // Written as the feed writes it, which is ordered by this text.
    private static string? Instant(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.ToUniversalTime().ToString("O") : null;
}
