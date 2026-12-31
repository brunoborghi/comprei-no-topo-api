using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Application.Abstractions;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market.Brapi;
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

public sealed partial class MarketCalendarService : IMarketCalendar
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);
    private readonly MarketProxyService _market;
    private readonly DadosDeMercadoService _ddm;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly BrapiClient? _brapi;
    private readonly BrapiCatalog? _catalog;

    public MarketCalendarService(
        MarketProxyService market,
        DadosDeMercadoService ddm,
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        BrapiClient? brapi = null,
        BrapiCatalog? catalog = null)
    {
        _market = market;
        _ddm = ddm;
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _brapi = brapi;
        _catalog = catalog;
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
        var companies = await CompaniesAsync(window.Accepted, ct);
        var results = ResultsAsync(companies, start, end, ct);
        var subscriptions = SubscriptionsAsync(companies, ct);
        await Parallel.ForEachAsync(symbols, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (ticker, token) =>
        {
            var remote = await window.Read("corporate:" + ticker, () => _market.GetCorporateEventsAsync(ticker, "1y", token), token, true);
            var dump = _ddm.GetCorporateEventsForTicker(ticker);
            if (dump.Count > 0) window.Success.Add("dump:" + ticker);
            foreach (var ev in remote.Concat(dump).OrderByDescending(e => e.Revision))
                bag.Add(Corporate(ev));
            if ((await results).Items.GetValueOrDefault(ticker) is { Count: > 0 } published)
            {
                window.Success.Add("earnings:" + ticker);
                foreach (var ev in published) bag.Add(ev);
                return;
            }
            foreach (var ev in await window.Read("earnings:" + ticker, () => LoadEarningsEventsAsync(ticker, token), token))
                bag.Add(ev with { Source = "yahoo", Confirmation = "estimated" });
        });
        items.AddRange(bag);
        items.AddRange((await subscriptions).Items.Values.SelectMany(i => i));
        if (companies.Length > 0)
        {
            ((await results).Missing ? window.Failed : window.Success).Add("brapi:earnings");
            ((await subscriptions).Missing ? window.Failed : window.Success).Add("brapi:subscriptions");
        }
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

    // Results and subscriptions of the companies asked for, from brapi. Neither throws because the provider did not answer.

    private static readonly TimeSpan OwnLimit = TimeSpan.FromSeconds(5), OwnRetry = TimeSpan.FromMinutes(5);
    // Apart from the shared cache, which has few entries for everyone.
    private readonly MemoryCache _own = new(new MemoryCacheOptions { SizeLimit = 2000 });
    private readonly SemaphoreSlim _resultsGate = new(1, 1), _subscriptionsGate = new(1, 1);

    /// Missing says that the provider did not answer for at least one company.
    private sealed record Own(IReadOnlyDictionary<string, IReadOnlyList<MarketCalendarItemDto>> Items, bool Missing);

    /// Items is null when the provider did not answer, to be asked again only after a while.
    private sealed record Kept(IReadOnlyList<MarketCalendarItemDto>? Items);

    /// Only companies: a fund in the route of the shares makes the provider refuse the whole batch.
    private async Task<string[]> CompaniesAsync(string[] tickers, CancellationToken ct)
    {
        if (_brapi is null || tickers.Length == 0) return [];
        var listed = _catalog is null ? null : await _catalog.PeekAsync(ct);
        return [.. tickers.Where(t => BrapiOwnershipReader.IsCompany(t, listed?.Find(t)?.SubType))];
    }

    /// Whole years, so that every window inside them shares one answer, and no further than the provider takes at once.
    private Task<Own> ResultsAsync(string[] companies, DateOnly start, DateOnly end, CancellationToken ct)
    {
        var year = DateTime.UtcNow.Year;
        var (from, to) = (Math.Max(start.Year, year - 5), Math.Min(end.Year, year + 2));
        if (from > to) return Task.FromResult(new Own(new Dictionary<string, IReadOnlyList<MarketCalendarItemDto>>(), false));
        return OwnAsync($"results:{from}-{to}:", companies, CacheTtl, _resultsGate, async (asked, token) =>
        {
            var batch = await _brapi!.EarningsCalendarAsync(asked, new(from, 1, 1), new(to, 12, 31), token);
            return (batch.Rows.Where(r => r is not null).SelectMany(r => (r.Tickers ?? []).Select(t => Result(BrapiSymbols.Canonical(t), r))), batch.Failed);
        }, ct);
    }

    /// The route is the one of the dividends, and nothing else of its answer is read here: a subscription is not income.
    private Task<Own> SubscriptionsAsync(string[] companies, CancellationToken ct) =>
        OwnAsync("subscriptions:", companies, TimeSpan.FromHours(24), _subscriptionsGate, async (asked, token) =>
        {
            var batch = await _brapi!.DividendsAsync(asked, DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-1), token);
            return (batch.Rows.Where(r => r is not null).SelectMany(r => (r.Data?.Subscriptions ?? []).Select(s => Subscription(BrapiSymbols.Canonical(r.RequestedSymbol), s))),
                batch.Failed);
        }, ct);

    private async Task<Own> OwnAsync(string scope, string[] companies, TimeSpan life, SemaphoreSlim gate,
        Func<string[], CancellationToken, Task<(IEnumerable<MarketCalendarItemDto?> Items, IReadOnlyList<string> Failed)>> ask, CancellationToken ct)
    {
        string[] Unknown() => [.. companies.Where(c => !_own.TryGetValue(scope + c, out _))];
        if (Unknown().Length > 0)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(OwnLimit);
            try
            {
                await gate.WaitAsync(limit.Token);
                try
                {
                    // Whoever had the gate may have asked for the same.
                    var unknown = Unknown();
                    if (unknown.Length > 0) await AskAsync(unknown, limit.Token);
                }
                finally { gate.Release(); }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        var known = companies.ToDictionary(c => c, c => _own.Get<Kept>(scope + c)?.Items);
        return new(known.Where(k => k.Value is not null).ToDictionary(k => k.Key, k => k.Value!), known.ContainsValue(null));

        async Task AskAsync(string[] unknown, CancellationToken token)
        {
            ILookup<string?, MarketCalendarItemDto>? items = null;
            IReadOnlyList<string> failed = unknown;
            try
            {
                var answer = await ask(unknown, token);
                items = answer.Items.OfType<MarketCalendarItemDto>().ToLookup(i => i.Ticker);
                failed = answer.Failed;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            foreach (var company in unknown)
                if (items is null || failed.Contains(company)) _own.Store(scope + company, new Kept(null), OwnRetry);
                else _own.Store(scope + company, new Kept([.. items[company]]), life);
        }
    }

    /// Null without a date. Only what the source calls confirmed is confirmed.
    private static MarketCalendarItemDto? Result(string ticker, BrapiEarnings row)
    {
        if (BrapiDay.Of(row.Date) is not { } day) return null;
        var period = string.IsNullOrWhiteSpace(row.FiscalPeriod) ? null : row.FiscalPeriod.Trim() + row.FiscalYear?.ToString(CultureInfo.InvariantCulture);
        var before = PreviousDate(row.DateChanges, day);
        return new($"{ticker}-earnings-{(row.FiscalYear is null ? null : period) ?? Iso(day)}", Iso(day)!,
            $"Balanço {ticker}" + (before is { } old ? $" (antes: {old.ToString(old.Year == day.Year ? "dd/MM" : "dd/MM/yyyy", CultureInfo.InvariantCulture)})" : ""),
            "Balanços", ticker)
        {
            Source = "brapi",
            Confirmation = row.DateStatus == "confirmed" ? "confirmed" : "estimated",
            Status = row.Status is "scheduled" or "published" or "overdue" ? row.Status : null,
            FiscalPeriod = period,
            CallDate = Iso(BrapiDay.Of(row.CallDate))
        };
    }

    /// The date the last change to the current one replaced. A change of the call is not one of the result.
    private static DateOnly? PreviousDate(IReadOnlyList<JsonElement>? changes, DateOnly day)
    {
        static string? Text(JsonElement change, string name) =>
            change.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return (changes ?? []).Where(c => c.ValueKind == JsonValueKind.Object && Text(c, "field")?.Contains("call", StringComparison.OrdinalIgnoreCase) != true)
            .Select(c => (From: BrapiDay.Of(Text(c, "from")), To: BrapiDay.Of(Text(c, "to")), At: Text(c, "announcedAt")))
            .Where(c => c.To == day && c.From is not null && c.From != day)
            .OrderBy(c => c.At, StringComparer.Ordinal).LastOrDefault().From;
    }

    /// Null without a date. It has no payment date, since nothing is received.
    private static MarketCalendarItemDto? Subscription(string ticker, BrapiSubscription? row)
    {
        var (start, record) = (BrapiDay.Of(row?.TradingPeriodStart), BrapiDay.Of(row?.LastDatePrior));
        if (row is null || (start ?? BrapiDay.Of(row.SubscriptionDate) ?? record) is not { } day) return null;
        var price = row.PriceUnit is > 0 ? row.PriceUnit : null;
        return new(string.Create(CultureInfo.InvariantCulture, $"{ticker}-subscription-{Iso(record ?? day)}-{row.Label?.Trim()}-{price}"), Iso(day)!,
            $"Subscrição {ticker}", "Subscrições", ticker)
        {
            Source = "brapi",
            RecordDate = Iso(record),
            TradingStart = Iso(start),
            TradingEnd = Iso(BrapiDay.Of(row.TradingPeriodEnd)),
            PriceUnit = price
        };
    }

    private static string? Iso(DateOnly? day) => day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\b(?:(?<dividend>dividendo?)|(?<income>rendimento)|(?<amortization>amortiza[cç][aã]o))(?<plural>s?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IncomeWords();

    /// The sources write the same event in English, in capitals and without accents. Only the title is rewritten:
    /// the label kept with the event is compared by who reads it.
    private static string Title(string label) => IncomeWords().Replace(label, word =>
        (word.Groups["dividend"].Success ? "Dividendo" : word.Groups["income"].Success ? "Rendimento" : "Amortização") +
        word.Groups["plural"].Value.ToLowerInvariant());

    public static MarketCalendarItemDto Corporate(ServerCorporateEvent ev)
    {
        var ex = NormalizeEventDate(ev.ExDate);
        var pay = NormalizeEventDate(ev.PaymentDate);
        var record = ev.RecordDate?.ToString("yyyy-MM-dd");
        var label = string.IsNullOrWhiteSpace(ev.Label) ? ev.Kind + " " + ev.Ticker : ev.Label;
        // Without a public identity, equal installments differ only in the payment date.
        var id = !string.IsNullOrWhiteSpace(ev.PublicEventId) ? ev.PublicEventId + ":" + ev.Installment
            : pay == null ? ev.Id : ev.Id + ":" + pay;
        return new(id, pay ?? ex ?? record ?? "", Title(label), MapCategory(ev.Kind), ev.Ticker)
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
