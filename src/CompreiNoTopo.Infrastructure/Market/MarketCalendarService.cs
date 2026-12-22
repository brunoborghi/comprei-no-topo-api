using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Intelligence;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed record MarketCalendarItemDto(
    string Id,
    string Date,
    string Title,
    string Category,
    string? Ticker);

public sealed class MarketCalendarService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);
    private readonly MarketProxyService _market;
    private readonly DadosDeMercadoService _ddm;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;

    public MarketCalendarService(
        MarketProxyService market,
        DadosDeMercadoService ddm,
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache)
    {
        _market = market;
        _ddm = ddm;
        _httpClientFactory = httpClientFactory;
        _cache = cache;
    }

    public async Task<object> GetCalendarAsync(
        string? from,
        string? to,
        string? tickers,
        string? category,
        int? page,
        int? limit,
        CancellationToken ct)
    {
        var start = ParseDate(from) ?? DateOnly.FromDateTime(DateTime.UtcNow.Date.AddMonths(-1));
        var end = ParseDate(to) ?? DateOnly.FromDateTime(DateTime.UtcNow.Date.AddMonths(3));
        var requested = (tickers ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase))
            .Where(t => MarketProxyService.IsSafeSymbol(t) && !MarketProxyService.IsNonExchangeTicker(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var tickerList = requested.Length == 0
            ? _ddm.GetDumpEventTickers().Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : requested;

        var cacheKey = $"calendar:{start:yyyy-MM-dd}:{end:yyyy-MM-dd}:{string.Join(',', tickerList)}:{category}";
        if (_cache.TryGetValue<List<MarketCalendarItemDto>>(cacheKey, out var cachedItems) && cachedItems is not null)
        {
            var (cachedPage, cachedLimit) = MarketFeedPaging.Normalize(page, limit);
            return new
            {
                items = MarketFeedPaging.Slice(cachedItems, cachedPage, cachedLimit),
                page = cachedPage,
                limit = cachedLimit,
                total = cachedItems.Count,
                from = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                to = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                fetchedAt = DateTimeOffset.UtcNow.ToString("O")
            };
        }

        var items = new List<MarketCalendarItemDto>();
        items.AddRange(await LoadCopomEventsAsync(ct));
        items.AddRange(await LoadFedEventsAsync(ct));

        var bag = new System.Collections.Concurrent.ConcurrentBag<MarketCalendarItemDto>();
        await Parallel.ForEachAsync(tickerList, new ParallelOptions
        {
            MaxDegreeOfParallelism = 6,
            CancellationToken = ct
        }, async (ticker, token) =>
        {
            var remote = await _market.GetCorporateEventsAsync(ticker, "1y", token);
            var dump = _ddm.GetCorporateEventsForTicker(ticker);
            foreach (var ev in remote.Concat(dump))
            {
                var rawDate = string.IsNullOrWhiteSpace(ev.PaymentDate) ? ev.ExDate : ev.PaymentDate!;
                var date = NormalizeEventDate(rawDate);
                if (date is null) continue;
                var label = string.IsNullOrWhiteSpace(ev.Label) ? $"{ev.Kind} {ticker}" : ev.Label;
                label = label.Replace("Dividend", "Dividendo", StringComparison.OrdinalIgnoreCase);
                bag.Add(new MarketCalendarItemDto(
                    ev.Id,
                    date,
                    label,
                    MapCategory(ev.Kind),
                    ticker));
            }

            foreach (var earnings in await LoadEarningsEventsAsync(ticker, token))
                bag.Add(earnings);
        });
        items.AddRange(bag);

        var filtered = items
            .Where(item =>
            {
                if (!DateOnly.TryParse(item.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    return false;
                if (date < start || date > end) return false;
                if (!string.IsNullOrWhiteSpace(category) &&
                    !item.Category.Equals(category.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;
                return true;
            })
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(item => item.Date, StringComparer.Ordinal)
            .ToList();

        _cache.Set(cacheKey, filtered, CacheTtl);

        var (safePage, safeLimit) = MarketFeedPaging.Normalize(page, limit);
        return new
        {
            items = MarketFeedPaging.Slice(filtered, safePage, safeLimit),
            page = safePage,
            limit = safeLimit,
            total = filtered.Count,
            from = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            to = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            fetchedAt = DateTimeOffset.UtcNow.ToString("O")
        };
    }

    public static List<MarketCalendarItemDto> MergeAndFilter(
        IEnumerable<MarketCalendarItemDto> source,
        DateOnly from,
        DateOnly to,
        IReadOnlyCollection<string> tickers,
        string? category,
        bool portfolioOnly)
    {
        var tickerSet = new HashSet<string>(tickers, StringComparer.OrdinalIgnoreCase);
        return source
            .Where(item =>
            {
                if (!DateOnly.TryParse(item.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    return false;
                if (date < from || date > to) return false;
                if (!string.IsNullOrWhiteSpace(category) &&
                    !item.Category.Equals(category, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!portfolioOnly) return true;
                if (string.IsNullOrWhiteSpace(item.Ticker)) return true;
                return tickerSet.Contains(item.Ticker);
            })
            .OrderBy(item => item.Date, StringComparer.Ordinal)
            .ToList();
    }

    private async Task<List<MarketCalendarItemDto>> LoadCopomEventsAsync(CancellationToken ct)
    {
        const string cacheKey = "calendar:copom";
        if (_cache.TryGetValue<List<MarketCalendarItemDto>>(cacheKey, out var cached) && cached is not null)
            return cached;

        var events = new List<MarketCalendarItemDto>();
        try
        {
            var client = _httpClientFactory.CreateClient("BcbCalendarUpstream");
            var start = DateTime.UtcNow.AddMonths(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var end = DateTime.UtcNow.AddMonths(14).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var url =
                $"https://www.bcb.gov.br/api/servico/sitebcb/calendario/anual?inicioAgenda='{start}'&fimAgenda='{end}'&lista=Reuni%C3%B5es%20do%20Copom";
            using var response = await client.GetAsync(url, ct);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                if (doc.RootElement.TryGetProperty("conteudo", out var content) &&
                    content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in content.EnumerateArray())
                    {
                        var raw = row.TryGetProperty("dataEvento", out var dateEl) ? dateEl.GetString() : null;
                        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                            continue;
                        var date = DateOnly.FromDateTime(dto.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        events.Add(new MarketCalendarItemDto(
                            $"copom-{date}",
                            date,
                            "Reunião do Copom — Banco Central do Brasil",
                            "Copom",
                            null));
                    }
                }
            }
        }
        catch
        {
            // Honest empty macro calendar when the official source is unavailable.
        }

        _cache.Set(cacheKey, events, CacheTtl);
        return events;
    }

    private async Task<List<MarketCalendarItemDto>> LoadFedEventsAsync(CancellationToken ct)
    {
        const string cacheKey = "calendar:fed";
        if (_cache.TryGetValue<List<MarketCalendarItemDto>>(cacheKey, out var cached) && cached is not null)
            return cached;

        var events = new List<MarketCalendarItemDto>();
        try
        {
            var client = _httpClientFactory.CreateClient("FedCalendarUpstream");
            using var response = await client.GetAsync(
                "https://www.federalreserve.gov/monetarypolicy/fomccalendars.htm",
                ct);
            if (response.IsSuccessStatusCode)
            {
                var html = await response.Content.ReadAsStringAsync(ct);
                events.AddRange(ParseFomcCalendar(html));
            }
        }
        catch
        {
            // Honest empty Fed calendar when the official source is unavailable.
        }

        _cache.Set(cacheKey, events, CacheTtl);
        return events;
    }

    public static List<MarketCalendarItemDto> ParseFomcCalendar(string html)
    {
        var events = new List<MarketCalendarItemDto>();
        if (string.IsNullOrWhiteSpace(html)) return events;

        var yearMatches = Regex.Matches(
            html,
            @"(20\d{2})\s+FOMC Meetings",
            RegexOptions.IgnoreCase);
        for (var i = 0; i < yearMatches.Count; i++)
        {
            var year = int.Parse(yearMatches[i].Groups[1].Value, CultureInfo.InvariantCulture);
            var start = yearMatches[i].Index + yearMatches[i].Length;
            var end = i + 1 < yearMatches.Count ? yearMatches[i + 1].Index : html.Length;
            var block = Regex.Replace(html[start..end], "<[^>]+>", " ");
            var meetings = Regex.Matches(
                block,
                @"(January|February|March|April|May|June|July|August|September|October|November|December)\s+(\d{1,2})(?:\s*[-–]\s*(\d{1,2}))?",
                RegexOptions.IgnoreCase);

            foreach (Match meeting in meetings)
            {
                if (!TryMonth(meeting.Groups[1].Value, out var month)) continue;
                var dayText = meeting.Groups[3].Success ? meeting.Groups[3].Value : meeting.Groups[2].Value;
                if (!int.TryParse(dayText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var day))
                    continue;
                if (day < 1 || day > DateTime.DaysInMonth(year, month)) continue;
                var date = new DateOnly(year, month, day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                events.Add(new MarketCalendarItemDto(
                    $"fed-{date}",
                    date,
                    "Reunião do FOMC — Federal Reserve",
                    "Fed",
                    null));
            }
        }

        return events
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(item => item.Date, StringComparer.Ordinal)
            .ToList();
    }

    private async Task<List<MarketCalendarItemDto>> LoadEarningsEventsAsync(
        string ticker,
        CancellationToken ct)
    {
        var cacheKey = $"calendar:earnings:{ticker}";
        if (_cache.TryGetValue<List<MarketCalendarItemDto>>(cacheKey, out var cached) && cached is not null)
            return cached;

        var events = new List<MarketCalendarItemDto>();
        try
        {
            var client = _httpClientFactory.CreateClient("MarketUpstream");
            foreach (var symbol in YahooSymbols(ticker))
            {
                var url =
                    $"https://query1.finance.yahoo.com/v10/finance/quoteSummary/{Uri.EscapeDataString(symbol)}?modules=calendarEvents";
                using var response = await client.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode) continue;
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                events.AddRange(ParseYahooEarnings(ticker, doc.RootElement));
                if (events.Count > 0) break;
            }
        }
        catch
        {
            // Honest empty earnings calendar when the upstream source is unavailable.
        }

        _cache.Set(cacheKey, events, TimeSpan.FromHours(6));
        return events;
    }

    public static List<MarketCalendarItemDto> ParseYahooEarnings(string ticker, JsonElement root)
    {
        var events = new List<MarketCalendarItemDto>();
        if (!root.TryGetProperty("quoteSummary", out var summary) ||
            !summary.TryGetProperty("result", out var results) ||
            results.ValueKind != JsonValueKind.Array ||
            results.GetArrayLength() == 0)
        {
            return events;
        }

        var first = results[0];
        if (!first.TryGetProperty("calendarEvents", out var calendar) ||
            !calendar.TryGetProperty("earnings", out var earnings) ||
            !earnings.TryGetProperty("earningsDate", out var dates) ||
            dates.ValueKind != JsonValueKind.Array)
        {
            return events;
        }

        foreach (var dateEl in dates.EnumerateArray())
        {
            string? iso = null;
            if (dateEl.ValueKind == JsonValueKind.Object &&
                dateEl.TryGetProperty("raw", out var raw) &&
                raw.ValueKind == JsonValueKind.Number)
            {
                iso = DateTimeOffset.FromUnixTimeSeconds(raw.GetInt64())
                    .UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            else if (dateEl.ValueKind == JsonValueKind.Object &&
                     dateEl.TryGetProperty("fmt", out var fmt))
            {
                iso = NormalizeEventDate(fmt.GetString());
            }

            if (iso is null) continue;
            events.Add(new MarketCalendarItemDto(
                $"{ticker}-earnings-{iso}",
                iso,
                $"Balanço {ticker}",
                "Balanços",
                ticker));
        }

        return events;
    }

    private static IEnumerable<string> YahooSymbols(string ticker)
    {
        yield return ticker;
        if (!ticker.Contains('.', StringComparison.Ordinal) &&
            Regex.IsMatch(ticker, "^[A-Z]{4}\\d{1,2}$"))
        {
            yield return $"{ticker}.SA";
        }
    }

    private static bool TryMonth(string raw, out int month)
    {
        month = raw.ToLowerInvariant() switch
        {
            "january" => 1,
            "february" => 2,
            "march" => 3,
            "april" => 4,
            "may" => 5,
            "june" => 6,
            "july" => 7,
            "august" => 8,
            "september" => 9,
            "october" => 10,
            "november" => 11,
            "december" => 12,
            _ => 0
        };
        return month > 0;
    }

    private static string MapCategory(string kind) =>
        kind.Contains("earn", StringComparison.OrdinalIgnoreCase) ||
        kind.Contains("balanç", StringComparison.OrdinalIgnoreCase) ||
        kind.Contains("result", StringComparison.OrdinalIgnoreCase)
            ? "Balanços"
            : kind.Contains("split", StringComparison.OrdinalIgnoreCase) ||
              kind.Contains("grup", StringComparison.OrdinalIgnoreCase)
                ? "Eventos"
                : "Datas-Com";

    private static DateOnly? ParseDate(string? raw) =>
        DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static string? NormalizeEventDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return DateOnly.FromDateTime(dto.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return null;
    }
}
