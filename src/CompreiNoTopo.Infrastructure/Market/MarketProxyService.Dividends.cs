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
    public void InvalidateCorporateEventsMemoryCache(string ticker)
    {
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        _cache.Remove($"events:{clean}");
    }

    public async Task<DividendSourceProbeResult> ProbeYahooDividendsAsync(string ticker, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            var fetched = await FetchYahooEventsAndMetaAsync(clean, "10y", cts.Token);
            var events = fetched.Events;
            var status = events.Count == 0 ? "empty" : "ok";
            return B3OfficialMarketDataService.BuildProbe("yahoo", status, started, events, events.Count == 0 ? "Yahoo sem eventos." : null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return B3OfficialMarketDataService.BuildProbe("yahoo", "timeout", started, [], "Timeout ao ler o Yahoo.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return B3OfficialMarketDataService.BuildProbe("yahoo", "error", started, [], ex.Message);
        }
    }

    public async Task<DividendSourceProbeResult> ProbeBrapiDividendsAsync(string ticker, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            var stored = _sharedMarketRepository is null || !BrapiCovers(clean) ? null
                : await _sharedMarketRepository.GetCorporateEventsCacheDocumentAsync(clean, cts.Token);
            var collection = await ReadBrapiDividendsAsync(clean, stored, mayAsk: true, cts.Token);
            await SaveBrapiAsync(clean, collection, []);
            if (!IsToday(collection.State.AnsweredAt))
            {
                return B3OfficialMarketDataService.BuildProbe("brapi", "error", started, [], "Brapi sem resposta hoje.");
            }

            var events = Told(BrapiEvents(clean, collection));
            return B3OfficialMarketDataService.BuildProbe("brapi", events.Count == 0 ? "empty" : "ok", started, events, events.Count == 0 ? "Brapi sem proventos." : null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return B3OfficialMarketDataService.BuildProbe("brapi", "timeout", started, [], "Timeout ao ler a Brapi.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return B3OfficialMarketDataService.BuildProbe("brapi", "error", started, [], ex.Message);
        }
    }

    /// Quantity events of the provider, by their last day with the old quantity.
    private static List<(string Day, double Factor)> BrapiQuantityFactors(JsonElement dividendsData)
    {
        var factors = new List<(string, double)>();
        var seen = new HashSet<(string, string, double)>();
        if (!dividendsData.TryGetProperty("stockDividends", out var stock) || stock.ValueKind != JsonValueKind.Array) return factors;
        foreach (var item in stock.EnumerateArray())
        {
            var day = GetString(item, "lastDatePrior");
            var label = WithoutAccents(GetString(item, "label")?.Trim().ToUpperInvariant());
            // Only the kinds checked against the unadjusted amounts. Any other label is left alone.
            if (label is not ("BONIFICACAO" or "DESDOBRAMENTO" or "GRUPAMENTO") || day is not { Length: >= 10 } ||
                GetNullableDouble(item, "factor") is not { } factor || factor <= 0) continue;
            // The same event listed once per share class is one event.
            if (seen.Add((day[..10], label, factor))) factors.Add((day[..10], factor));
        }
        return factors;
    }

    private static string? WithoutAccents(string? text) => text is null ? null
        : string.Concat(text.Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));

    /// Version of the rule that gives each dividend the amount paid on its day, here and in the feed.
    /// Raise it when the rule changes: every stored history is then rebuilt from what the sources said.
    /// 1 rebuilt the amount from the adjusted one. 2 is the amount of the day as brapi tells it, and is the rule
    /// of the tickers it covers while it is the first source.
    internal const int RestatementRule = 2;
    internal const int AdjustedRule = 1;

    private bool NeedsRestatement(string clean, CorporateEventsCacheDocument document) => !(document.Restatement >= RuleOf(clean));

    /// A document keeps amortizations, which are neither income nor an event the readers know.
    private static List<ServerCorporateEvent> Told(List<ServerCorporateEvent> events) =>
        events.Exists(e => e.Kind == Amortization) ? events.FindAll(e => e.Kind != Amortization) : events;

    /// True when no stored dividend of the source is older than the first day rebuilt. One that is keeps
    /// an amount nobody can vouch for.
    private static bool Reaches(IEnumerable<ServerCorporateEvent> stored, string source, string? from) =>
        !stored.Any(e => IsCashKind(e.Kind) && e.Source.Equals(source, StringComparison.OrdinalIgnoreCase) &&
            (from is null || string.CompareOrdinal(e.ExDate, from) < 0));

    /// The market feed divides each past dividend by the splits and bonuses that came after it.
    /// Its own quantity events undo that: the income of a day is the quantity held then times
    /// the amount paid then.
    public static List<ServerCorporateEvent> RestateFeedDividends(IReadOnlyList<ServerCorporateEvent> events)
    {
        var later = events.Where(e => !IsCashKind(e.Kind) && e.Numerator is > 0 && e.Denominator is > 0)
            .Select(e => (e.ExDate, Factor: e.Numerator!.Value / e.Denominator!.Value)).ToList();
        if (later.Count == 0) return events.ToList();
        return events.Select(e =>
        {
            if (!IsCashKind(e.Kind) || e.AmountPerShare is not > 0) return e;
            // A dividend dated on the split day is already in the new quantity.
            var factor = later.Where(q => string.CompareOrdinal(q.ExDate, e.ExDate) > 0).Aggregate(1d, (f, q) => f * q.Factor);
            if (Math.Abs(factor - 1) < 1e-9) return e;
            var amount = Math.Round(e.AmountPerShare.Value * factor, 6);
            return e with
            {
                Id = $"{e.Ticker}_div_{e.ExDate}_{amount.ToString("F4", CultureInfo.InvariantCulture)}",
                AmountPerShare = amount
            };
        }).ToList();
    }

    /// For the answers of the older route, still stored or asked for when the feed comes first.
    internal static List<ServerCorporateEvent> ParseBrapiCashDividends(string clean, JsonElement divData)
    {
        var events = new List<ServerCorporateEvent>();
        if (!divData.TryGetProperty("cashDividends", out var cashDivs) ||
            cashDivs.ValueKind != JsonValueKind.Array)
        {
            return events;
        }

        var later = BrapiQuantityFactors(divData);
        foreach (var cd in cashDivs.EnumerateArray())
        {
            var rate = GetNullableDouble(cd, "rate");
            var exRaw = GetString(cd, "lastDatePrior") ?? GetString(cd, "paymentDate");
            if (rate is not > 0 || string.IsNullOrWhiteSpace(exRaw) || exRaw.Length < 10) continue;

            var exDate = exRaw[..10];
            // The provider divides the amount by every later quantity event; the holder got the amount of the day.
            rate *= later.Where(q => string.CompareOrdinal(q.Day, exDate) >= 0).Aggregate(1d, (f, q) => f * q.Factor);
            var payRaw = GetString(cd, "paymentDate");
            var payDate = !string.IsNullOrWhiteSpace(payRaw) && payRaw.Length >= 10 ? payRaw[..10] : null;
            var labelRaw = GetString(cd, "label") ?? "";
            var upperLabel = labelRaw.ToUpperInvariant();
            var kind = upperLabel.Contains("JCP") || upperLabel.Contains("JRS") ? "jcp" : "dividend";
            var amtKey = Math.Round(rate.Value, 4).ToString("F4", CultureInfo.InvariantCulture);
            events.Add(new ServerCorporateEvent(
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
                string.IsNullOrWhiteSpace(labelRaw) ? (kind == "jcp" ? "JCP" : "Dividendo") : labelRaw,
                // The payment date may stand in for the day above, but it is not the record date.
                RecordDate: DateOnly.TryParseExact(GetString(cd, "lastDatePrior") is { Length: >= 10 } last ? last[..10] : null,
                    "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var record) ? record : null));
        }

        return events;
    }

    /// <summary>
    /// Collapses duplicate cash dividends from B3/Yahoo/Brapi/CVM, and the same split or bonus told by two sources.
    /// The event that stays keeps the identifiers of the ones it stands for.
    /// </summary>
    public static List<ServerCorporateEvent> CanonicalizeServerEvents(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        bool brapiFirst = false)
    {
        if (events.Count <= 1) return events.ToList();

        var cash = new List<(ServerCorporateEvent Event, HistoricalDividendEvent Historical)>();
        var passthrough = new List<ServerCorporateEvent>();
        var quantity = new HashSet<(string, string, double?, double?)>();
        foreach (var ev in events)
        {
            var historical = TryMapCashEvent(ev);
            // A deadline says nothing against the date another source has.
            if (brapiFirst && IsDeadline(ev)) historical = historical is null ? null : historical with { PaymentDate = null };
            if (historical is null)
            {
                // The same split read twice is one event. Two would never match the ledger.
                if (IsCashKind(ev.Kind) || ev.Kind == Amortization || quantity.Add((ev.Kind.ToLowerInvariant(), ev.ExDate, ev.Numerator, ev.Denominator)))
                    passthrough.Add(ev);
                continue;
            }

            cash.Add((ev, historical));
        }
        passthrough = JoinQuantityEvents(passthrough, brapiFirst);

        if (cash.Count <= 1)
        {
            return cash.Select(c => c.Event).Concat(passthrough).OrderBy(e => e.ExDate, StringComparer.Ordinal).ToList();
        }

        var assetClass = CorporateDividendCanonicalizer.LooksLikeListedFiiTicker(ticker) ? "FIIs" : null;
        var canonical = CorporateDividendCanonicalizer.SelectCanonical(cash.Select(x => x.Historical).ToList(), assetClass, ticker, brapiFirst)
            .Select(p =>
            {
                var kept = Named(cash[p.Index].Event, p.Absorbed.Select(i => cash[i].Event));
                return p.PaymentDate == cash[p.Index].Historical.PaymentDate ? kept : Paid(kept, Iso(p.PaymentDate!.Value));
            }).ToList();
        if (cash.Any(c => c.Event.PublicEventId != null))
        {
            var explicitEvents = cash.Where(c => c.Event.PublicEventId != null)
                .GroupBy(c => (c.Event.PublicEventId, c.Event.Installment, c.Event.Kind))
                .Select(g => g.OrderByDescending(c => c.Event.Revision).First().Event);
            canonical = CanonicalizeServerEvents(ticker, cash.Where(c => c.Event.PublicEventId == null)
                .Select(c => c.Event).ToList(), brapiFirst).Concat(explicitEvents).ToList();
        }
        canonical.AddRange(passthrough);
        return canonical
            .OrderBy(e => e.ExDate, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsDeadline(ServerCorporateEvent ev) => ev.Marks?.Contains(EventMarks.PaymentDateDeadline) == true;

    /// The event with a payment date that is no longer missing nor a deadline.
    private static ServerCorporateEvent Paid(ServerCorporateEvent ev, string day) =>
        ev with { PaymentDate = day, Marks = TextSet.Of((ev.Marks ?? Enumerable.Empty<string>()).Where(m => m != EventMarks.PaymentDateDeadline)) };

    /// The event with the identifiers the others had, so that what was saved with one of them still finds it.
    private static ServerCorporateEvent Named(ServerCorporateEvent ev, IEnumerable<ServerCorporateEvent> others) => ev with
    {
        Aliases = TextSet.Of((ev.Aliases ?? Enumerable.Empty<string>()).Concat(others.SelectMany(o => (o.Aliases ?? Enumerable.Empty<string>()).Append(o.Id)))
            .Where(id => id != ev.Id))
    };

    /// Two sources date the same split or bonus a few days apart, and write its ratio in their own way. The first source stays.
    private static List<ServerCorporateEvent> JoinQuantityEvents(List<ServerCorporateEvent> events, bool brapiFirst)
    {
        static bool Same(ServerCorporateEvent a, ServerCorporateEvent b) =>
            !a.Source.Equals(b.Source, StringComparison.OrdinalIgnoreCase) && a.Numerator is > 0 && a.Denominator is > 0 && b.Numerator is > 0 && b.Denominator is > 0 &&
            Math.Abs(a.Numerator.Value / a.Denominator.Value * b.Denominator.Value / b.Numerator.Value - 1) <= 0.01 &&
            DateOnly.TryParseExact(a.ExDate, "yyyy-MM-dd", out var x) && DateOnly.TryParseExact(b.ExDate, "yyyy-MM-dd", out var y) &&
            Math.Abs(x.DayNumber - y.DayNumber) <= 5;
        var kept = new List<ServerCorporateEvent>();
        foreach (var ev in events.OrderByDescending(e => e.Source.Equals(BrapiSource, StringComparison.OrdinalIgnoreCase) == brapiFirst))
        {
            var index = kept.FindIndex(k => Same(k, ev));
            if (index < 0) kept.Add(ev);
            else kept[index] = Named(kept[index], [ev]);
        }
        return kept;
    }

    /// <summary>
    /// True when any cash dividend/JCP is missing the official payment date.
    /// A sync fallback must not treat that cache as complete.
    /// </summary>
    public static bool CashEventsLackPaymentDate(IReadOnlyList<ServerCorporateEvent> events) =>
        events.Any(e =>
            (e.Kind.Equals("dividend", StringComparison.OrdinalIgnoreCase) ||
             e.Kind.Equals("jcp", StringComparison.OrdinalIgnoreCase)) &&
            string.IsNullOrWhiteSpace(e.PaymentDate));

    /// <summary>
    /// Merges a fresh official or upstream series into the stored history.
    /// Incoming cash events replace the overlapping window; older months already cached stay.
    /// With brapi first its events stay too, and the incoming ones complete them.
    /// </summary>
    public static List<ServerCorporateEvent> MergeOfficialDividendHistory(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> existing,
        IReadOnlyList<ServerCorporateEvent> incoming,
        bool brapiFirst = false)
    {
        if (incoming.Count == 0)
        {
            return CanonicalizeServerEvents(ticker, existing, brapiFirst);
        }

        DateOnly? cutoff = null;
        foreach (var ev in incoming)
        {
            if (!IsCashKind(ev.Kind)) continue;
            if (!DateOnly.TryParseExact(ev.ExDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exDate))
            {
                continue;
            }

            cutoff = cutoff is null || exDate < cutoff ? exDate : cutoff;
        }

        var kept = new List<ServerCorporateEvent>();
        foreach (var ev in existing)
        {
            if (!IsCashKind(ev.Kind) || brapiFirst && ev.Source.Equals(BrapiSource, StringComparison.OrdinalIgnoreCase))
            {
                kept.Add(ev);
                continue;
            }

            if (cutoff is null ||
                !DateOnly.TryParseExact(ev.ExDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exDate) ||
                exDate < cutoff.Value.AddDays(-3))
            {
                kept.Add(ev);
            }
        }

        kept.AddRange(incoming);
        return CanonicalizeServerEvents(ticker, kept, brapiFirst);
    }

    /// Merges one collection into the stored history without losing what a source did not
    /// return this time. A source replaces only its own events, and only inside the window
    /// it answered for: the market feed from the start of its range, the others from their
    /// oldest event. A source that failed or returned nothing keeps what was stored.
    public static List<ServerCorporateEvent> MergeCollectedHistory(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> existing,
        IReadOnlyList<ServerCorporateEvent> collected,
        DateOnly? feedFrom,
        bool brapiFirst = false)
    {
        // A source may reach further back with its quantity events than with its dividends.
        static (string, bool) Window(ServerCorporateEvent e) => (e.Source.ToLowerInvariant(), IsCashKind(e.Kind));
        var windows = new Dictionary<(string, bool), string>();
        if (feedFrom is { } start) windows[("yahoo", true)] = windows[("yahoo", false)] = Iso(start);
        foreach (var group in collected.Where(e => !e.Source.Equals("yahoo", StringComparison.OrdinalIgnoreCase)).GroupBy(Window))
            windows[group.Key] = group.Select(e => e.ExDate).Order(StringComparer.Ordinal).First();
        var replaced = existing.ToLookup(e => windows.TryGetValue(Window(e), out var from) && string.CompareOrdinal(e.ExDate, from) >= 0);
        return CanonicalizeServerEvents(ticker, replaced[false].Concat(Inherit(collected, replaced[true].ToList(), brapiFirst))
            .OrderBy(e => e.ExDate, StringComparer.Ordinal).ToList(), brapiFirst);
    }

    /// The new events with what the ones they replace already knew: the previous identifiers and, with brapi first, the
    /// payment date another source had completed. Only when there is no doubt that it is the same event.
    private static IEnumerable<ServerCorporateEvent> Inherit(IReadOnlyList<ServerCorporateEvent> collected, List<ServerCorporateEvent> replaced, bool brapiFirst)
    {
        static (string, string, string) Place(ServerCorporateEvent e) => (e.Source.ToLowerInvariant(), e.Kind.ToLowerInvariant(), e.ExDate);
        var before = replaced.ToLookup(Place);
        var places = collected.ToLookup(Place);
        return collected.Select(ev =>
        {
            foreach (var old in before[Place(ev)])
            {
                var open = ev.PaymentDate is null || IsDeadline(ev);
                if (!(open || old.PaymentDate is null || old.PaymentDate == ev.PaymentDate)) continue;
                if (old.Id != ev.Id && ev.Aliases?.Contains(old.Id) != true && (before[Place(ev)].Count() > 1 || places[Place(ev)].Count() > 1)) continue;
                ev = Named(ev, [old]);
                if (brapiFirst && open && old.PaymentDate is { } day && !IsDeadline(old)) ev = Paid(ev, day);
            }
            return ev;
        });
    }

    private static bool IsCashKind(string kind) =>
        kind.Equals("dividend", StringComparison.OrdinalIgnoreCase) ||
        kind.Equals("jcp", StringComparison.OrdinalIgnoreCase);

    private static HistoricalDividendEvent? TryMapCashEvent(ServerCorporateEvent ev)
    {
        var isDiv = ev.Kind.Equals("dividend", StringComparison.OrdinalIgnoreCase);
        var isJcp = ev.Kind.Equals("jcp", StringComparison.OrdinalIgnoreCase);
        if ((!isDiv && !isJcp) || ev.AmountPerShare is not > 0) return null;
        if (!DateOnly.TryParseExact(ev.ExDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exDate))
        {
            return null;
        }

        DateOnly? payDate = null;
        if (!string.IsNullOrWhiteSpace(ev.PaymentDate) &&
            DateOnly.TryParseExact(ev.PaymentDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var pd))
        {
            payDate = pd;
        }

        return new HistoricalDividendEvent(
            exDate,
            ev.AmountPerShare.Value,
            ev.Currency,
            isJcp,
            payDate,
            ev.Source,
            ev.Label);
    }

    private async Task<(List<ServerCorporateEvent> Events, JsonElement? Meta, List<double> Sparkline)> SafeFetchYahooEventsAsync(
        string clean,
        string range,
        CancellationToken ct)
    {
        try
        {
            return await FetchYahooEventsAndMetaAsync(clean, range, ct);
        }
        catch
        {
            return ([], null, []);
        }
    }

    private async Task<(List<ServerCorporateEvent> Events, bool? Answered)> SafeFetchB3OfficialDividendsAsync(string clean, CancellationToken ct)
    {
        try
        {
            return _b3OfficialService is not null
                ? await _b3OfficialService.ReadOfficialDividendsAsync(clean, ct)
                : ([], null);
        }
        catch
        {
            return ([], false);
        }
    }
}
