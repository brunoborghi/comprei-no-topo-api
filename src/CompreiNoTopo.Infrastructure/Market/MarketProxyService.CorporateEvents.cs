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
        CancellationToken ct)
    {
        var result = new System.Collections.Concurrent.ConcurrentDictionary<string, List<ServerCorporateEvent>>(StringComparer.OrdinalIgnoreCase);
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
                using var perTickerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perTickerCts.CancelAfter(TimeSpan.FromSeconds(4));
                var events = await GetCorporateEventsAsync(ticker, "10y", perTickerCts.Token);
                if (events.Count > 0)
                {
                    result[ticker] = events;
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

    public async Task<List<ServerCorporateEvent>> GetCorporateEventsAsync(
        string ticker,
        string range,
        CancellationToken ct,
        bool bypassCache = false,
        bool includeOfficialDividends = true, bool publish = true)
    {
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        if (!IsSafeSymbol(clean) || IsNonExchangeTicker(clean)) return [];

        var cacheKey = $"events:{clean}|{range}";
        if (!bypassCache && _cache.TryGetValue(cacheKey, out List<ServerCorporateEvent>? cached) && cached is not null)
        {
            return CanonicalizeServerEvents(clean, cached);
        }

        if (!bypassCache && _sharedMarketRepository is not null)
        {
            var persisted = await _sharedMarketRepository.GetCachedCorporateEventsAsync(clean, TimeSpan.FromHours(24), ct);
            if (persisted is { Count: > 0 })
            {
                var canonicalPersisted = CanonicalizeServerEvents(clean, persisted);
                if (canonicalPersisted.Count != persisted.Count)
                {
                    await _sharedMarketRepository.SaveCachedCorporateEventsAsync(clean, canonicalPersisted, ct);
                }
                _cache.Store(cacheKey, canonicalPersisted, TimeSpan.FromHours(6));
                return canonicalPersisted;
            }
        }

        using var upstreamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        upstreamCts.CancelAfter(TimeSpan.FromSeconds(5));
        var uct = upstreamCts.Token;

        var yahooTask = SafeFetchYahooEventsAsync(clean, range, uct);
        var brapiTask = SafeFetchBrapiDetailedQuoteAsync(clean, uct);
        var b3Task = includeOfficialDividends && _b3OfficialService is not null && IsBrazilianExchangeTicker(clean)
            ? SafeFetchB3OfficialDividendsAsync(clean, uct)
            : Task.FromResult<List<ServerCorporateEvent>>([]);
        await Task.WhenAll(yahooTask, brapiTask, b3Task);

        var merged = new Dictionary<string, ServerCorporateEvent>(StringComparer.Ordinal);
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
        if (!publish) return list;
        _cache.Store(cacheKey, list, TimeSpan.FromHours(6));
        if (_sharedMarketRepository is not null && list.Count > 0)
        {
            await _sharedMarketRepository.SaveCachedCorporateEventsAsync(clean, list, ct);
        }
        return list;
    }
}
