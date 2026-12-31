using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Application.Abstractions;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    string? Ticker)
{
    public int Revision { get; init; } = 1;
    public string Source { get; init; } = "unknown";
    public string Confirmation { get; init; } = "unknown";
    public string? RecordDate { get; init; }
    public string? ExDate { get; init; }
    public string? PaymentDate { get; init; }
    public string? EventDate => string.IsNullOrEmpty(Date) ? null : Date;
    public DateTimeOffset CollectedAt { get; init; } = DateTimeOffset.UtcNow;

    // Only in a result: scheduled, published or overdue, the period and the day of the call.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FiscalPeriod { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CallDate { get; init; }

    // Only in a subscription, with the price in reais.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TradingStart { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TradingEnd { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PriceUnit { get; init; }
}

public sealed class MarketCalendarService : IMarketCalendar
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
        CancellationToken ct, bool includeUndated = false)
    {
        var window = new FeedWindow((tickers ?? "").Split(','), ParseDate(from), ParseDate(to), true);
        var start = window.From!.Value;
        var end = window.To!.Value;
        var items = new List<MarketCalendarItemDto>();
        var copom = window.Read("bcb", () => LoadCopomEventsAsync(ct), ct);
        var fed = window.Read("fed", () => LoadFedEventsAsync(ct), ct, true);
        items.AddRange((await copom).Select(e => e with { Source = "bcb", Confirmation = "scheduled" }));
        items.AddRange((await fed).Select(e => e with { Source = "fed", Confirmation = "scheduled" }));
        var bag = new System.Collections.Concurrent.ConcurrentBag<MarketCalendarItemDto>();
        var symbols = window.Accepted.Length == 0 && string.IsNullOrWhiteSpace(tickers) && !includeUndated
            ? _ddm.GetDumpEventTickers().ToArray() : window.Accepted;
        await Parallel.ForEachAsync(symbols, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (ticker, token) =>
        {
            var remote = await window.Read("corporate:" + ticker, () => _market.GetCorporateEventsAsync(ticker, "1y", token), token, true);
            var dump = _ddm.GetCorporateEventsForTicker(ticker);
            if (dump.Count > 0) window.Success.Add("dump:" + ticker);
            foreach (var ev in remote.Concat(dump).OrderByDescending(e => e.Revision))
                bag.Add(Corporate(ev));
            foreach (var ev in await window.Read("earnings:" + ticker, () => LoadEarningsEventsAsync(ticker, token), token))
                bag.Add(ev with { Source = "yahoo", Confirmation = "estimated" });
        });
        items.AddRange(bag);
        var filtered = SelectEvents(items, start, end, category, includeUndated);
        var (p, size) = MarketFeedPaging.Normalize(page, limit);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var dates = filtered.Select(e => DateOnly.TryParseExact(e.Date, "yyyy-MM-dd", out var d) ? d : (DateOnly?)null).ToList();
        return new
        {
            items = MarketFeedPaging.Slice(filtered, p, size),
            page = p,
            limit = size,
            total = filtered.Count,
            from = start.ToString("yyyy-MM-dd"),
            to = end.ToString("yyyy-MM-dd"),
            coverage = window.Coverage(start < today.AddMonths(-2) || end > today.AddMonths(14) || filtered.Any(e => e.EventDate == null), dates.Min(), dates.Max()),
            fetchedAt = DateTimeOffset.UtcNow.ToString("O")
        };
    }

    public static MarketCalendarItemDto Corporate(ServerCorporateEvent ev)
    {
        var ex = NormalizeEventDate(ev.ExDate);
        var pay = NormalizeEventDate(ev.PaymentDate);
        var record = ev.RecordDate?.ToString("yyyy-MM-dd");
        var label = string.IsNullOrWhiteSpace(ev.Label) ? ev.Kind + " " + ev.Ticker : ev.Label;
        // Without a public identity, equal installments differ only in the payment date.
        var id = !string.IsNullOrWhiteSpace(ev.PublicEventId) ? ev.PublicEventId + ":" + ev.Installment
            : pay == null ? ev.Id : ev.Id + ":" + pay;
        return new(id, pay ?? ex ?? record ?? "", label.Replace("Dividend", "Dividendo", StringComparison.OrdinalIgnoreCase), MapCategory(ev.Kind), ev.Ticker)
        { Source = ev.Source, RecordDate = record, ExDate = ex, PaymentDate = pay, Revision = ev.Revision };
    }
    public static List<MarketCalendarItemDto> SelectEvents(IEnumerable<MarketCalendarItemDto> items, DateOnly start, DateOnly end, string? category, bool undated)
        => WithoutUndatedCopies(items.ToList()).GroupBy(e => (e.Ticker, e.Id)).Select(g => g.OrderByDescending(e => e.Revision).ThenByDescending(e => e.EventDate != null).ThenBy(e => e.Source).First())
            .Where(e => string.IsNullOrWhiteSpace(category) || e.Category.Equals(category.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(e => DateOnly.TryParseExact(e.Date, "yyyy-MM-dd", out var day) ? day >= start && day <= end : undated)
            .OrderBy(e => e.EventDate == null).ThenBy(e => e.Date, StringComparer.Ordinal).ThenBy(e => e.Ticker, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();

    private static IEnumerable<MarketCalendarItemDto> WithoutUndatedCopies(List<MarketCalendarItemDto> items)
    {
        var dated = items.Where(e => e.PaymentDate != null && e.Id.EndsWith(":" + e.PaymentDate, StringComparison.Ordinal))
            .Select(e => (e.Ticker, e.Id[..^(e.PaymentDate!.Length + 1)])).ToHashSet();
        return items.Where(e => e.PaymentDate != null || !dated.Contains((e.Ticker, e.Id)));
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
        var cacheKey = $"calendar:copom:{DateTime.UtcNow:yyyyMMdd}";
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
            response.EnsureSuccessStatusCode();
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
                else throw new InvalidDataException();
            }
        }
        catch
        {
            ct.ThrowIfCancellationRequested(); throw new HttpRequestException("Agenda indisponível");
        }

        _cache.Store(cacheKey, events, CacheTtl);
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
            response.EnsureSuccessStatusCode();
            if (response.IsSuccessStatusCode)
            {
                var html = await response.Content.ReadAsStringAsync(ct);
                events.AddRange(ParseFomcCalendar(html));
                if (events.Count == 0) throw new InvalidDataException();
            }
        }
        catch
        {
            ct.ThrowIfCancellationRequested(); throw new HttpRequestException("Agenda indisponível");
        }

        _cache.Store(cacheKey, events, CacheTtl);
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
            bool answered = false;
            foreach (var symbol in YahooSymbols(ticker))
            {
                var url =
                    $"https://query1.finance.yahoo.com/v10/finance/quoteSummary/{Uri.EscapeDataString(symbol)}?modules=calendarEvents";
                using var response = await client.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode) continue;
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                if (!doc.RootElement.TryGetProperty("quoteSummary", out var q) || !q.TryGetProperty("result", out var r) || r.ValueKind != JsonValueKind.Array) continue;
                answered = true;
                events.AddRange(ParseYahooEarnings(ticker, doc.RootElement));
                if (events.Count > 0) break;
            }
            if (!answered) throw new InvalidDataException();
        }
        catch
        {
            ct.ThrowIfCancellationRequested(); throw new HttpRequestException("Agenda indisponível");
        }

        _cache.Store(cacheKey, events, TimeSpan.FromHours(6));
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

            iso ??= "";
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
