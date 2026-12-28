using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Application.UseCases.Market;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Services;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed partial class MarketProxyService
{
    private async Task<(List<ServerCorporateEvent> Events, JsonElement? Meta, List<double> Sparkline)> FetchYahooEventsAndMetaAsync(
        string cleanTicker,
        string range,
        CancellationToken ct)
    {
        foreach (var yahooSym in ToYahooCandidates(cleanTicker))
        {
            using var doc = await FetchYahooChartAsync(yahooSym, range, "1wk", includeEvents: true, ct);
            if (doc is null || !TryGetChartResult0(doc.RootElement, out var res0)) continue;

            var events = new List<ServerCorporateEvent>();
            var currency = res0.TryGetProperty("meta", out var metaEl) &&
                           string.Equals(GetString(metaEl, "currency"), "BRL", StringComparison.OrdinalIgnoreCase)
                ? "BRL"
                : IsBrazilianExchangeTicker(cleanTicker) ? "BRL" : "USD";

            if (res0.TryGetProperty("events", out var evObj) && evObj.ValueKind == JsonValueKind.Object)
            {
                if (evObj.TryGetProperty("dividends", out var divObj) && divObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in divObj.EnumerateObject())
                    {
                        var amount = GetNullableDouble(prop.Value, "amount");
                        var unix = prop.Value.TryGetProperty("date", out var dEl) && dEl.ValueKind == JsonValueKind.Number
                            ? dEl.GetInt64()
                            : 0L;
                        if (amount is not > 0 || unix <= 0) continue;
                        var exDate = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        events.Add(new ServerCorporateEvent(
                            $"{cleanTicker}_div_{exDate}_{amount.Value.ToString("F4", CultureInfo.InvariantCulture)}",
                            cleanTicker,
                            "dividend",
                            exDate,
                            null,
                            Math.Round(amount.Value, 6),
                            null,
                            null,
                            null,
                            currency,
                            "yahoo",
                            currency == "BRL" ? "Provento" : "Dividend"));
                    }
                }

                if (evObj.TryGetProperty("splits", out var spObj) && spObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in spObj.EnumerateObject())
                    {
                        var num = GetNullableDouble(prop.Value, "numerator") ?? 0;
                        var den = GetNullableDouble(prop.Value, "denominator") ?? 0;
                        var unix = prop.Value.TryGetProperty("date", out var dEl) && dEl.ValueKind == JsonValueKind.Number
                            ? dEl.GetInt64()
                            : 0L;
                        if (num <= 0 || den <= 0 || Math.Abs(num - den) < 0.0001 || unix <= 0) continue;

                        var exDate = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        var ratio = GetString(prop.Value, "splitRatio") ?? $"{num}:{den}";
                        var isSmallBonus = num > den && (num / den) < 1.5;
                        var kind = isSmallBonus ? "bonus" : "split";
                        var label = kind == "bonus"
                            ? $"Bonificação {Math.Round(((num / den) - 1d) * 100d)}% ({ratio})"
                            : num > den ? $"Desdobramento {ratio}" : $"Agrupamento {ratio}";

                        events.Add(new ServerCorporateEvent(
                            $"{cleanTicker}_{kind}_{exDate}_{Regex.Replace(ratio, "[^0-9]", "_")}",
                            cleanTicker,
                            kind,
                            exDate,
                            exDate,
                            null,
                            num,
                            den,
                            ratio,
                            currency,
                            "yahoo",
                            label));
                    }
                }
            }

            var sparkline = new List<double>();
            if (res0.TryGetProperty("indicators", out var indEl) &&
                indEl.TryGetProperty("quote", out var qArr) &&
                qArr.ValueKind == JsonValueKind.Array && qArr.GetArrayLength() > 0)
            {
                sparkline = ReadDoubleArray(qArr[0], "close")
                    .Where(v => v is > 0)
                    .Select(v => Math.Round(v!.Value, 2))
                    .TakeLast(12)
                    .ToList();
            }

            events.Sort((a, b) => string.CompareOrdinal(a.ExDate, b.ExDate));
            JsonElement? metaClone = res0.TryGetProperty("meta", out var m) ? m.Clone() : null;
            return (events, metaClone, sparkline);
        }

        return ([], null, []);
    }

    public async Task<IReadOnlyDictionary<string, List<ServerCorporateEvent>>> GetCorporateEventsBatchAsync(
        IReadOnlyList<string> tickers,
        CancellationToken ct) => (await GetCorporateEventsCoverageAsync(tickers, ct)).Events;

    public async Task<CorporateEventsBatch> GetCorporateEventsCoverageAsync(
        IReadOnlyList<string> tickers,
        CancellationToken ct)
    {
        var result = new System.Collections.Concurrent.ConcurrentDictionary<string, List<ServerCorporateEvent>>(StringComparer.OrdinalIgnoreCase);
        var covered = new System.Collections.Concurrent.ConcurrentDictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
        var failed = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var unique = tickers
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        using var sem = new SemaphoreSlim(10);
        var tasks = unique.Select(async ticker =>
        {
            try
            {
                await sem.WaitAsync(ct);
                try
                {
                    using var perTickerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    perTickerCts.CancelAfter(TimeSpan.FromSeconds(4));
                    var read = await ReadCorporateEventsAsync(ticker, "10y", perTickerCts.Token);
                    if (read.Events.Count > 0) result[ticker] = read.Events;
                    if (read.CoveredFrom is { } from) covered[ticker] = from;
                    if (read.Failed) failed[ticker] = true;
                }
                finally
                {
                    sem.Release();
                }
            }
            catch
            {
                // The ticker is reported as failed. Absence alone would read as "no events".
                failed[ticker] = true;
            }
        });

        await Task.WhenAll(tasks);
        return new(result, covered, failed.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>> GetMonthlyClosesBatchAsync(
        IReadOnlyList<string> tickers,
        CancellationToken ct)
    {
        var result = new System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
        var unique = tickers
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unique.Count == 0) return result;

        using var sem = new SemaphoreSlim(10);
        var tasks = unique.Select(async ticker =>
        {
            await sem.WaitAsync(ct);
            try
            {
                if (_sharedMarketRepository is not null)
                {
                    var cached = await _sharedMarketRepository.GetCachedMonthlyClosesAsync(ticker, TimeSpan.FromDays(7), ct);
                    if (cached is { Count: > 0 })
                    {
                        result[ticker] = cached;
                        return;
                    }
                }

                using var perTickerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perTickerCts.CancelAfter(TimeSpan.FromSeconds(4));
                var candles = await GetCandlesAsync(ticker, "10y", "1mo", perTickerCts.Token);
                if (candles is { Bars.Count: > 0 })
                {
                    var monthly = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (var bar in candles.Bars)
                    {
                        if (bar.Close <= 0) continue;
                        var dt = DateTimeOffset.FromUnixTimeSeconds(bar.Time).UtcDateTime;
                        var ym = $"{dt.Year:D4}-{dt.Month:D2}";
                        monthly[ym] = Math.Round(bar.Close, 4);
                    }
                    if (monthly.Count > 0)
                    {
                        result[ticker] = monthly;
                        if (_sharedMarketRepository is not null)
                        {
                            try { await _sharedMarketRepository.SaveCachedMonthlyClosesAsync(ticker, monthly, CancellationToken.None); }
                            catch { /* best-effort cache */ }
                        }
                    }
                }
            }
            catch
            {
                // Graceful skip per ticker
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks);
        return result;
    }

    internal sealed record CorporateEventsRead(List<ServerCorporateEvent> Events, DateOnly? CoveredFrom, bool Failed);

    /// The collection always asks the feed for this range, whatever the caller needs, so the
    /// stored history is the same for every reader.
    private const string CollectedRange = "10y";

    internal static DateOnly RangeStart(string range, DateOnly today) => range switch
    {
        "max" => DateOnly.MinValue,
        _ when range.EndsWith('y') && int.TryParse(range[..^1], out var years) && years > 0 => today.AddYears(-years),
        _ when range.EndsWith("mo", StringComparison.Ordinal) && int.TryParse(range[..^2], out var months) && months > 0 => today.AddMonths(-months),
        _ => today.AddYears(-5)
    };

    private static List<ServerCorporateEvent> Within(List<ServerCorporateEvent> events, string range)
    {
        var from = RangeStart(range, DateOnly.FromDateTime(DateTime.UtcNow));
        if (from == DateOnly.MinValue) return events;
        var cutoff = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return events.Where(e => string.CompareOrdinal(e.ExDate, cutoff) >= 0).ToList();
    }

    public async Task<List<ServerCorporateEvent>> GetCorporateEventsAsync(
        string ticker,
        string range,
        CancellationToken ct,
        bool bypassCache = false,
        bool includeOfficialDividends = true, bool publish = true) =>
        (await ReadCorporateEventsAsync(ticker, range, ct, bypassCache, includeOfficialDividends, publish)).Events;

    internal async Task<CorporateEventsRead> ReadCorporateEventsAsync(
        string ticker,
        string range,
        CancellationToken ct,
        bool bypassCache = false,
        bool includeOfficialDividends = true, bool publish = true)
    {
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        if (!IsSafeSymbol(clean) || IsNonExchangeTicker(clean)) return new([], null, false);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        // A day of slack: the stored start does not move while the requested one does.
        var needed = RangeStart(range, today).AddDays(1);
        var cacheKey = $"events:{clean}";
        if (!bypassCache && _cache.TryGetValue(cacheKey, out CorporateEventsRead? cached) && cached is not null &&
            (cached.Failed || cached.CoveredFrom <= needed))
        {
            return cached with { Events = Within(cached.Events, range) };
        }

        CorporateEventsCacheDocument? stored = null;
        if (publish && _sharedMarketRepository is not null)
        {
            stored = await _sharedMarketRepository.GetCorporateEventsCacheDocumentAsync(clean, ct);
            var storedFrom = DateOnly.TryParseExact(stored?.CoveredFrom, "yyyy-MM-dd", out var parsed) ? parsed : (DateOnly?)null;
            // A document without the covered range may be a partial collection.
            if (!bypassCache && stored is { Events.Count: > 0 } saved && storedFrom <= needed &&
                !CompreiNoTopo.Application.Services.CorporateEventsCachePolicy.IsExpired(saved.UpdatedAt, TimeSpan.FromHours(24), DateTimeOffset.UtcNow))
            {
                var canonicalPersisted = CanonicalizeServerEvents(clean, saved.Events);
                if (canonicalPersisted.Count != saved.Events.Count)
                {
                    await _sharedMarketRepository.SaveCorporateEventHistoryAsync(clean, canonicalPersisted, null, CancellationToken.None);
                }
                var fresh = new CorporateEventsRead(canonicalPersisted, storedFrom, false);
                _cache.Store(cacheKey, fresh, TimeSpan.FromHours(6));
                return fresh with { Events = Within(canonicalPersisted, range) };
            }
        }

        using var upstreamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Shorter than the batch limit of a ticker: a slow source loses its own answer, not the others'.
        upstreamCts.CancelAfter(TimeSpan.FromSeconds(3));
        var uct = upstreamCts.Token;

        var feedRange = RangeStart(range, today) < RangeStart(CollectedRange, today) ? range : CollectedRange;
        var yahooTask = SafeFetchYahooEventsAsync(clean, feedRange, uct);
        var brapiTask = SafeFetchBrapiDetailedQuoteAsync(clean, uct);
        var b3Task = includeOfficialDividends && _b3OfficialService is not null && IsBrazilianExchangeTicker(clean)
            ? SafeFetchB3OfficialDividendsAsync(clean, uct)
            : Task.FromResult<List<ServerCorporateEvent>>([]);
        await Task.WhenAll(yahooTask, brapiTask, b3Task);

        var merged = new Dictionary<string, ServerCorporateEvent>(StringComparer.Ordinal);
        // The feed answers with the chart metadata even when the ticker has no event.
        var feedAnswered = (await yahooTask).Meta is not null;
        foreach (var ev in (await yahooTask).Events)
        {
            var amt = ev.AmountPerShare.HasValue ? Math.Round(ev.AmountPerShare.Value, 4).ToString("F4", CultureInfo.InvariantCulture) : "0";
            var k = $"{ev.Kind}_{ev.ExDate}_{amt}";
            merged[k] = ev;
        }

        using var brapiDoc = (await brapiTask);
        if (brapiDoc is not null &&
            brapiDoc.RootElement.TryGetProperty("dividendsData", out var divData) &&
            divData.TryGetProperty("cashDividends", out var cashDivs) &&
            cashDivs.ValueKind == JsonValueKind.Array)
        {
            foreach (var cd in cashDivs.EnumerateArray())
            {
                var rate = GetNullableDouble(cd, "rate");
                var exRaw = GetString(cd, "lastDatePrior") ?? GetString(cd, "paymentDate");
                if (rate is not > 0 || string.IsNullOrWhiteSpace(exRaw) || exRaw.Length < 10) continue;

                var exDate = exRaw[..10];
                var payRaw = GetString(cd, "paymentDate");
                var payDate = !string.IsNullOrWhiteSpace(payRaw) && payRaw.Length >= 10 ? payRaw[..10] : null;
                var labelRaw = GetString(cd, "label") ?? "";
                var upperLabel = labelRaw.ToUpperInvariant();
                var kind = upperLabel.Contains("JCP") || upperLabel.Contains("JRS") ? "jcp" : "dividend";
                var amtKey = Math.Round(rate.Value, 4).ToString("F4", CultureInfo.InvariantCulture);

                merged[$"{kind}_{exDate}_{payDate}_{amtKey}"] = new ServerCorporateEvent(
                    $"{clean}_{kind}_{exDate}_{amtKey}",
                    clean,
                    kind,
                    exDate,
                    payDate,
                    Math.Round(rate.Value, 6),
                    null,
                    null,
                    null,
                    "BRL",
                    "brapi",
                    string.IsNullOrWhiteSpace(labelRaw) ? (kind == "jcp" ? "JCP" : "Dividendo") : labelRaw);
            }
        }

        foreach (var b3Ev in (await b3Task))
        {
            var amtKey = b3Ev.AmountPerShare.HasValue ? Math.Round(b3Ev.AmountPerShare.Value, 4).ToString("F4", CultureInfo.InvariantCulture) : "0";
            merged[$"{b3Ev.Kind}_{b3Ev.ExDate}_{b3Ev.PaymentDate}_{amtKey}"] = b3Ev;
        }

        var list = CanonicalizeServerEvents(
            clean,
            merged.Values.OrderBy(e => e.ExDate, StringComparer.Ordinal).ToList());
        if (!publish) return new(list, null, !feedAnswered);

        var feedFrom = feedAnswered ? RangeStart(feedRange, today) : (DateOnly?)null;
        var previousFrom = DateOnly.TryParseExact(stored?.CoveredFrom, "yyyy-MM-dd", out var before) ? before : (DateOnly?)null;
        var coveredFrom = feedFrom is { } now && previousFrom is { } then ? (now < then ? now : then) : feedFrom ?? previousFrom;
        var history = MergeCollectedHistory(clean, stored?.Events ?? [], list, feedFrom);
        var read = new CorporateEventsRead(history, coveredFrom, !feedAnswered);
        // A failed collection is retried soon and never stands for "no events".
        _cache.Store(cacheKey, read, feedAnswered ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(10));
        if (_sharedMarketRepository is not null && history.Count > 0 &&
            (stored is null || !stored.Events.SequenceEqual(history) || feedFrom != null && coveredFrom != previousFrom))
        {
            // The caller's limit may already be over. The history collected is still worth keeping.
            await _sharedMarketRepository.SaveCorporateEventHistoryAsync(clean, history, feedFrom == null ? null : coveredFrom, CancellationToken.None);
        }
        return read with { Events = Within(history, range) };
    }
}
