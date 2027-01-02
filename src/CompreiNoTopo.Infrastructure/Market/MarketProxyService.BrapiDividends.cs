using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

/// The answer about one ticker as it is stored, with the fields the parser reads. Rule tells it from an answer of the
/// older route. A null list means that the provider answered without that data.
internal sealed record BrapiKept(int Rule, IReadOnlyList<BrapiCashDividend>? CashDividends, IReadOnlyList<BrapiStockDividend>? StockDividends)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static BrapiKept Of(BrapiDividends? data) => new(MarketProxyService.RestatementRule, data?.CashDividends, data?.StockDividends);

    /// The routes of the funds have no quantity event.
    public static BrapiKept Of(IEnumerable<BrapiFundDividend> rows) => new(MarketProxyService.RestatementRule, [.. rows.Select(r =>
        new BrapiCashDividend(r.Label, r.Rate, r.RawRate, r.LastDatePrior, r.ExDate, r.PaymentDate, null, r.ApprovedOn ?? r.DeclaredDate, null))], null);

    public string ToText() => JsonSerializer.Serialize(this, Json);

    /// Null when the text is an answer of the older route, or cannot be read.
    public static BrapiKept? Read(string? text)
    {
        if (text is null) return null;
        try
        {
            return JsonSerializer.Deserialize<BrapiKept>(text, Json) is { Rule: >= MarketProxyService.RestatementRule } kept ? kept : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// True when the text is an answer without any event, of whatever route: the older one has no rule, and Read refuses it.
    public static bool IsEmpty(string? text)
    {
        if (text is null) return false;
        try
        {
            return JsonSerializer.Deserialize<BrapiKept>(text, Json) is { CashDividends: null or { Count: 0 }, StockDividends: null or { Count: 0 } };
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// The step of brapi in the official collection. Gaps counts the tickers it did not answer about today.
public sealed record BrapiDividendStep(int Tickers, int Gaps, IReadOnlyList<string> Issues)
{
    /// Tickers the provider says it has no dividends of, and never had. They are not in Gaps: asking again brings nothing.
    public int NotCovered { get; init; }
    /// Tickers the provider left out of an answer that came, and never told any event of: it said nothing of them so far, or
    /// its last answer was empty. They have no income there, and are not in Gaps. One with income stored from any source is.
    public int Empty { get; init; }
}

public sealed partial class MarketProxyService
{
    private const string Amortization = "amortization";
    private static readonly DateOnly FirstFundIncome = new(1990, 1, 1);
    // From this record date on the raw amount was checked against the one rebuilt from the adjusted one.
    private const string RawRateCheckedFrom = "2008-06-30";
    private static readonly TimeSpan BrapiStepLimit = TimeSpan.FromSeconds(60);

    private bool BrapiDividendsFirst => Sources.BrapiFirst(MarketData.Dividends);
    private bool BrapiQuantityFirst => Sources.BrapiFirst(MarketData.QuantityEvents);

    /// True when the dividends come from the routes that have the amount paid. They need the key.
    private bool BrapiRaw => IsBrapiTokenConfigured && BrapiDividendsFirst;

    /// The rule a stored history of the ticker has to follow.
    private int RuleOf(string clean) => BrapiRaw && BrapiCovers(clean) ? RestatementRule : AdjustedRule;

    [GeneratedRegex(@"^[A-Z][A-Z0-9]{3}\d{1,2}B?F$", RegexOptions.None, 1000)]
    private static partial Regex FractionalTicker();

    private static string BrapiCode(string clean) => FractionalTicker().IsMatch(clean) ? clean[..^1] : BrapiSymbols.ToBrapi(clean);

    // Reading

    /// The events of an answer, at the amount paid on the day and dated as the older route was: by the last day with the right.
    internal static List<ServerCorporateEvent> ParseBrapi(string clean, BrapiKept kept)
    {
        var events = new List<ServerCorporateEvent>();
        var factors = QuantityFactors(kept.StockDividends ?? []);
        foreach (var c in kept.CashDividends ?? [])
        {
            var record = BrapiDay.Of(c.LastDatePrior);
            var pay = BrapiDay.Of(c.PaymentDate);
            if (c.RawRate is not > 0 || (record ?? pay) is not { } day) continue;
            var amount = c.RawRate.Value;
            var exDate = Iso(day);
            var label = c.Label?.Trim() ?? "";
            var plain = WithoutAccents(label.ToUpperInvariant())!;
            var kind = plain.Contains("AMORTIZACAO", StringComparison.Ordinal) ? Amortization
                : plain.Contains("JCP", StringComparison.Ordinal) || plain.Contains("JRS", StringComparison.Ordinal) ? "jcp" : "dividend";
            string Id(double value) => $"{clean}_{kind}_{exDate}_{Math.Round(value, 4).ToString("F4", CultureInfo.InvariantCulture)}";
            var id = Id(amount);
            // What the previous rule called this event: the adjusted amount times every later quantity event.
            var previous = kind == Amortization || c.Rate is not > 0 ? id
                : Id(c.Rate.Value * factors.Where(q => string.CompareOrdinal(q.Day, exDate) >= 0).Aggregate(1d, (f, q) => f * q.Factor));
            events.Add(new(id, clean, kind, exDate, pay is { } paid ? Iso(paid) : null, amount, null, null, null, "BRL", BrapiSource,
                label.Length > 0 ? label : kind == "jcp" ? "JCP" : "Dividendo", Announcement: BrapiDay.Of(c.ApprovedOn), RecordDate: record)
            {
                Aliases = previous == id ? null : TextSet.Of(previous),
                Marks = TextSet.Of(string.CompareOrdinal(exDate, RawRateCheckedFrom) < 0 ? EventMarks.RawRateUnchecked : "",
                    c.PaymentDateIsDeadline == true && pay is not null ? EventMarks.PaymentDateDeadline : "")
            });
        }
        events.AddRange(QuantityEvents(clean, kept.StockDividends ?? []));
        return events;
    }

    private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// Only the kinds checked against the amounts of before them. Any other label is left alone.
    private static string? QuantityLabel(string? label) =>
        WithoutAccents(label?.Trim().ToUpperInvariant()) is "BONIFICACAO" or "DESDOBRAMENTO" or "GRUPAMENTO"
            ? WithoutAccents(label!.Trim().ToUpperInvariant()) : null;

    private static List<(string Day, double Factor)> QuantityFactors(IReadOnlyList<BrapiStockDividend> stock) =>
        [.. stock.Where(s => QuantityLabel(s.Label) is not null && s.Factor is > 0 && BrapiDay.Of(s.LastDatePrior) is not null)
            .Select(s => (Day: s.LastDatePrior![..10], Label: QuantityLabel(s.Label), Factor: s.Factor!.Value)).Distinct().Select(s => (s.Day, s.Factor))];

    /// Dated by the first day with the new quantity, as the ledger and the feed are.
    private static IEnumerable<ServerCorporateEvent> QuantityEvents(string clean, IReadOnlyList<BrapiStockDividend> stock)
    {
        var rows = stock.Select(s => (Label: QuantityLabel(s.Label), Day: BrapiDay.Of(s.ExDate) ?? NextWeekday(BrapiDay.Of(s.LastDatePrior)), Ratio: Ratio(s)))
            .Where(s => s.Label is not null && s.Day is not null && s.Ratio is { New: > 0, Old: > 0 }).Distinct();
        foreach (var day in rows.GroupBy(s => s.Day!.Value))
        {
            // A reverse split and a split of the same day may undo each other: no quantity changed.
            if (Math.Abs(day.Aggregate(1d, (f, s) => f * s.Ratio!.Value.New / s.Ratio.Value.Old) - 1) < 1e-6) continue;
            foreach (var (label, _, ratio) in day)
            {
                var (shares, old) = ratio!.Value;
                if (Math.Abs(shares / old - 1) < 1e-6) continue;
                var kind = label == "BONIFICACAO" ? "bonus" : "split";
                var text = FormattableString.Invariant($"{shares}:{old}");
                var exDate = Iso(day.Key);
                yield return new($"{clean}_{kind}_{exDate}_{Regex.Replace(text, "[^0-9]", "_")}", clean, kind, exDate, exDate, null, shares, old, text, "BRL",
                    BrapiSource, label switch
                    {
                        "BONIFICACAO" => $"Bonificação {Math.Round((shares / old - 1) * 100)}% ({text})",
                        "DESDOBRAMENTO" => $"Desdobramento {text}",
                        _ => $"Agrupamento {text}"
                    });
            }
        }
    }

    private static DateOnly? NextWeekday(DateOnly? day)
    {
        if (day is not { } next) return null;
        do next = next.AddDays(1); while (next.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
        return next;
    }

    /// "1,03 para 1" is 1.03 new shares for each old one. The factor alone is the same number for one old share.
    private static (double New, double Old)? Ratio(BrapiStockDividend stock)
    {
        static double? Part(string text) => double.TryParse(text.Replace(".", "", StringComparison.Ordinal).Replace(',', '.'), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;
        var parts = stock.CompleteFactor?.Split("para", StringSplitOptions.TrimEntries) ?? [];
        if (parts.Length == 2 && Part(parts[0]) is { } shares && Part(parts[1]) is { } old) return (shares, old);
        return stock.Factor is > 0 and var factor ? (factor, 1) : null;
    }

    // Asking

    /// The route is of the kind of the asset: the provider refuses a fund among the shares, and the whole batch with it.
    /// A ticker left out of the result was not asked. Null means that it was, and there was no answer about it.
    private async Task<Dictionary<string, string?>> RequestBrapiRawAsync(IReadOnlyCollection<string> tickers, CancellationToken ct)
    {
        var answers = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (ct.IsCancellationRequested || BrapiClosed(quote: false)) return answers;
        var codes = tickers.GroupBy(BrapiCode, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var kinds = await BrapiKindsAsync(codes.Keys, ct);
        string[] shares = [.. codes.Keys.Where(c => kinds.GetValueOrDefault(c) is { } kind && kind is not ("fii" or "etf" or "fi-infra" or "fi-agro" or "fip" or "fidc"))];
        string[] estate = [.. codes.Keys.Where(c => kinds.GetValueOrDefault(c) == "fii")];
        string[] funds = [.. codes.Keys.Where(c => kinds.GetValueOrDefault(c) is "etf" or "fi-infra" or "fi-agro" or "fip" or "fidc")];
        // Nobody told what these are. One that looks like a fund waits, and the others go alone, to spoil no batch.
        string[] unknown = [.. codes.Keys.Where(c => !kinds.ContainsKey(c) && !CorporateDividendCanonicalizer.LooksLikeListedFiiTicker(c))];

        async Task SharesAsync(string[] symbols)
        {
            var batch = await _brapi.DividendsAsync(symbols, null, ct);
            var rows = batch.Rows.GroupBy(r => BrapiSymbols.Canonical(r.RequestedSymbol), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            Take(symbols, batch.Failed, code => rows.TryGetValue(code, out var row) ? BrapiKept.Of(row.Data).ToText() : null);
        }
        async Task FundsAsync(string[] symbols, Func<string[], Task<BrapiBatch<BrapiFundDividend>>> ask)
        {
            var batch = await ask(symbols);
            var rows = batch.Rows.ToLookup(r => BrapiSymbols.Canonical(r.Symbol), StringComparer.Ordinal);
            // One list for the whole batch: a fund that is not in it has no income there.
            Take(symbols, batch.Failed, code => BrapiKept.Of(rows[code]).ToText());
        }
        void Take(string[] symbols, IReadOnlyList<string> failed, Func<string, string?> data)
        {
            // A batch the budget held back never left. One refused by the provider pauses the key, and did.
            var held = BrapiClosed(quote: false) && !BrapiPaused(true);
            lock (answers)
                foreach (var code in symbols)
                {
                    var lost = failed.Contains(code);
                    if (lost && held) continue;
                    var text = lost ? null : data(code);
                    foreach (var ticker in codes[code])
                    {
                        answers[ticker] = text;
                        if (!lost && text is null) _cache.Store(OmittedKey(ticker), true, TimeSpan.FromHours(24));
                        else _cache.Remove(OmittedKey(ticker));
                    }
                }
        }
        async Task Safely(string[] symbols, Func<Task> ask)
        {
            if (symbols.Length == 0) return;
            try
            {
                await ask();
            }
            catch (Exception)
            {
                // The time of the caller ended. The request was spent either way.
                Take(symbols, symbols, _ => null);
            }
        }
        await Task.WhenAll([Safely(shares, () => SharesAsync(shares)),
            Safely(estate, () => FundsAsync(estate, s => _brapi.RealEstateDividendsAsync(s, FirstFundIncome, ct))),
            Safely(funds, () => FundsAsync(funds, s => _brapi.FundDividendsAsync(s, FirstFundIncome, ct))),
            .. unknown.Select(code => Safely([code], () => SharesAsync([code])))]);
        return answers;
    }

    /// The kind of each ticker, from the stored catalog or, for one it does not have, from the coverage the provider does not count.
    private async Task<Dictionary<string, string>> BrapiKindsAsync(IEnumerable<string> codes, CancellationToken ct)
    {
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var catalog = await _tickers.PeekAsync(ct);
            var missing = new List<string>();
            foreach (var code in codes)
                if ((catalog?.Find(code)?.SubType ?? (_cache.TryGetValue("brapi:kind:" + code, out string? known) ? known : null)) is { } kind) kinds[code] = kind;
                else missing.Add(code);
            if (missing.Count == 0) return kinds;
            foreach (var row in (await _brapi.CoverageAsync(missing, ct)).Rows)
            {
                if (row.SubType?.Trim().ToLowerInvariant() is not { Length: > 0 } kind) continue;
                var code = BrapiSymbols.Canonical(row.RequestedSymbol);
                kinds[code] = kind;
                _cache.Store("brapi:kind:" + code, kind, TimeSpan.FromHours(24));
            }
        }
        catch (Exception)
        {
            // Without the kinds, only what cannot be a fund is asked.
        }
        return kinds;
    }

    /// Asks in batches for the tickers whose turn it is. The answer or the failure is the one of the day for each of them,
    /// and is stored here. A ticker another reader is asking about is left to it. Never throws.
    /// Again asks also for what failed today.
    private async Task PrepareBrapiAsync(IReadOnlyCollection<string> due, IReadOnlyDictionary<string, CorporateEventsCacheDocument> stored, CancellationToken ct,
        bool again = false)
    {
        if (!BrapiRaw || due.Count == 0) return;
        var turns = new Dictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        try
        {
            foreach (var ticker in due)
            {
                var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_brapiTurns.TryAdd(ticker, turn)) turns[ticker] = turn;
            }
            var known = turns.Keys.ToDictionary(t => t, t => KnownBrapi(t, stored.GetValueOrDefault(t)), StringComparer.Ordinal);
            string[] open = [.. known.Where(k => !(again ? IsToday(k.Value.State.AnsweredAt) : BrapiAskedToday(k.Value.State))).Select(k => k.Key)];
            var answers = await RequestBrapiRawAsync(open, ct);
            await Parallel.ForEachAsync(answers, new ParallelOptions { MaxDegreeOfParallelism = 10 }, async (answer, _) =>
                await SaveBrapiAsync(answer.Key, KeepBrapi(answer.Key, known[answer.Key], answer.Value), []));
        }
        catch (Exception)
        {
            // Each ticker still reads what is stored about it.
        }
        finally
        {
            foreach (var (ticker, turn) in turns)
            {
                _brapiTurns.TryRemove(ticker, out _);
                turn.SetResult();
            }
        }
    }

    // The official collection

    /// True when this process knows an answer of today, whoever asked for it.
    internal bool BrapiAnsweredToday(string clean) => BrapiRaw && IsToday(KnownBrapi(clean, null).State.AnsweredAt);

    private static string UncoveredKey(string clean) => "brapi:uncovered:" + clean;
    private static string OmittedKey(string clean) => "brapi:omitted:" + clean;

    /// True when the last answer that came left this ticker out. A failure says nothing about it.
    private bool BrapiOmitted(string clean) => _cache.TryGetValue(OmittedKey(clean), out _);

    /// True when the official collection found that the provider has no dividends of this ticker, or left it out without ever having any.
    internal bool BrapiLacks(string clean) => BrapiRaw && _cache.TryGetValue(UncoveredKey(clean), out _);

    /// Of the tickers without an answer, the ones the provider does not cover. One it answered about before is not among them:
    /// it stopped answering, and somebody has to know. The route is not counted.
    private async Task<HashSet<string>> UncoveredAsync(IReadOnlyCollection<string> tickers,
        IReadOnlyDictionary<string, CorporateEventsCacheDocument> stored, CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var never = tickers.Where(t => KnownBrapi(t, stored.GetValueOrDefault(t)).State.AnsweredAt is null).ToLookup(BrapiCode, StringComparer.Ordinal);
        if (never.Count == 0) return found;
        foreach (var row in (await _brapi.CoverageAsync(never.Select(g => g.Key), ct)).Rows)
        {
            var kind = row.SubType?.Trim().ToLowerInvariant();
            var lacks = row.Status == "unknown" || row.Status == "available" && kind switch
            {
                // The other funds have a route the coverage has no field for.
                null or "etf" or "fi-infra" or "fi-agro" or "fip" or "fidc" => false,
                "fii" => row.AvailableData?.FiiDividends == false,
                _ => row.AvailableData?.StockDividends == false
            };
            if (!lacks) continue;
            foreach (var ticker in never[BrapiSymbols.Canonical(row.RequestedSymbol)])
            {
                found.Add(ticker);
                _cache.Store(UncoveredKey(ticker), true, TimeSpan.FromHours(24));
            }
        }
        return found;
    }

    /// Brings the answer of the day of each ticker into its stored history, before B3 is asked. Within the ration of the
    /// reconcile. Null when brapi is not the first source. A failure is told and never thrown: B3 comes next either way.
    public async Task<BrapiDividendStep?> CollectBrapiDividendsAsync(IReadOnlyList<string> tickers, CancellationToken ct)
    {
        if (!BrapiRaw) return null;
        string[] covered = [.. tickers.Select(BrapiSymbols.Canonical).Distinct(StringComparer.Ordinal).Where(BrapiCovers)];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(BrapiStepLimit);
        var gaps = 0;
        HashSet<string> uncovered = [], empty = [];
        BrapiDividendStep Told(bool stopped)
        {
            string[] lost = [.. covered.Where(t => !uncovered.Contains(t) && !empty.Contains(t) && !BrapiAnsweredToday(t))];
            var omitted = lost.Count(BrapiOmitted);
            return new(covered.Length, stopped ? lost.Length : gaps, [.. stopped || gaps > omitted ? ["brapi_dividends_unavailable"] : Array.Empty<string>(),
                .. omitted > 0 ? ["brapi_dividends_omitted"] : Array.Empty<string>(),
                .. uncovered.Count > 0 ? ["brapi_dividends_not_covered"] : Array.Empty<string>(),
                .. empty.Count > 0 ? ["brapi_dividends_empty"] : Array.Empty<string>()])
            { NotCovered = uncovered.Count, Empty = empty.Count };
        }
        try
        {
            var (due, known) = await RationBrapiAsync(covered, covered.ToHashSet(StringComparer.Ordinal), limit.Token);
            await PrepareBrapiAsync(due, known, limit.Token);
            // A failure is the one of the day for every other reader. Here it is asked once more, in this run and in a new one.
            // What did not fit in the ration did not fail, and waits for its turn.
            string[] missing = _brapi.Budget.Reconcile is var ration && (ration == 0 || BrapiClosed(quote: false)) ? [] :
                [.. covered.Where(t => KnownBrapi(t, known.GetValueOrDefault(t)).State is var state && !IsToday(state.AnsweredAt) &&
                    (due.Contains(t) || IsToday(state.FailedAt))).Take(ration)];
            if (missing.Length > 0)
            {
                uncovered = await UncoveredAsync(missing, known, limit.Token);
                // Left out of an answer: asking again brings the same.
                await PrepareBrapiAsync([.. missing.Where(t => !uncovered.Contains(t) && !BrapiOmitted(t))], known, limit.Token, again: true);
                foreach (var ticker in missing.Where(t => !uncovered.Contains(t) && BrapiOmitted(t)))
                {
                    if (KnownBrapi(ticker, known.GetValueOrDefault(ticker)).State.AnsweredAt is not null && !await BrapiNeverPaidAsync(ticker, limit.Token)) continue;
                    empty.Add(ticker);
                    _cache.Store(UncoveredKey(ticker), true, TimeSpan.FromHours(24));
                }
                await KeepCoverageAsync([.. uncovered.Select(t => (t, IncomeSources.NotCovered)), .. empty.Select(t => (t, IncomeSources.Empty))]);
            }
            await Parallel.ForEachAsync(covered, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = limit.Token }, async (ticker, token) =>
            {
                var stored = _sharedMarketRepository is null ? null : await _sharedMarketRepository.GetCorporateEventsCacheDocumentAsync(ticker, token);
                var answer = KnownBrapi(ticker, stored);
                if (!IsToday(answer.State.AnsweredAt))
                {
                    if (!uncovered.Contains(ticker) && !empty.Contains(ticker)) Interlocked.Increment(ref gaps);
                    return;
                }
                // Asked for by another process: the step of B3 has to know it too.
                _cache.Store("brapi:dividends:" + ticker, answer, TimeSpan.FromHours(24));
                await JoinBrapiAsync(ticker, stored, stored?.Events ?? [], answer);
                InvalidateCorporateEventsMemoryCache(ticker);
            });
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Told(stopped: true);
        }
        return Told(stopped: false);
    }

    /// True when the last answer stored about the ticker had no event, and no source has income of it.
    private async Task<bool> BrapiNeverPaidAsync(string clean, CancellationToken ct) => _sharedMarketRepository is not null &&
        await _sharedMarketRepository.GetCorporateEventsCacheDocumentAsync(clean, ct) is { } stored && BrapiKept.IsEmpty(stored.BrapiDividends) &&
        !stored.Events.Any(e => e.AmountPerShare is > 0 || e.Source == BrapiSource);

    /// What was found about tickers the provider says nothing of, for who reads the income later in another process.
    /// It only explains a gap: a failure to keep it does not stop the collection.
    private async Task KeepCoverageAsync(IReadOnlyList<(string Ticker, string Found)> tickers)
    {
        if (_sharedMarketRepository is null) return;
        try
        {
            foreach (var (ticker, found) in tickers)
            {
                await _sharedMarketRepository.SaveCorporateEventSourcesAsync(ticker, new Dictionary<string, SourceCollection>
                { [IncomeSources.Coverage] = new(AnsweredAt: DateTimeOffset.UtcNow.ToString("O"), Answer: found) }, null, CancellationToken.None);
                InvalidateCorporateEventsMemoryCache(ticker);
            }
        }
        catch (Exception)
        {
            // The reason stays the general one until the next collection.
        }
    }

    /// The history with the answer of today in it, stored when it changed.
    private async Task<IReadOnlyList<ServerCorporateEvent>> JoinBrapiAsync(string clean, CorporateEventsCacheDocument? stored,
        IReadOnlyList<ServerCorporateEvent> before, BrapiCollection brapi)
    {
        var answer = BrapiEvents(clean, brapi);
        var (events, divergences) = AdmitBrapi(stored, before, [], answer, brapi);
        await SaveDivergencesAsync(clean, stored, divergences);
        // The feed's own amounts followed the rule already: only the ones of brapi were waiting for the new one.
        var restated = stored is { Restatement: >= AdjustedRule } && NeedsRestatement(clean, stored) && BrapiKept.Read(brapi.Data) is not null &&
            Reaches(stored.Events, BrapiSource, OldestCash(answer));
        if (events.Count == 0 && !restated) return before;
        var history = MergeCollectedHistory(clean, before, events, feedFrom: null, BrapiDividendsFirst);
        if (_sharedMarketRepository is not null && (restated || !before.SequenceEqual(history)))
            await _sharedMarketRepository.SaveCorporateEventHistoryAsync(clean, history, null, CancellationToken.None, restated ? RestatementRule : null);
        return history;
    }

    /// What of the answer may enter the history. A settled window and an amount nobody could check never take the place of
    /// what is stored. Divergences is null when nothing was compared.
    private (List<ServerCorporateEvent> Events, IReadOnlyList<DividendDivergence>? Divergences) AdmitBrapi(CorporateEventsCacheDocument? stored,
        IReadOnlyList<ServerCorporateEvent> before, IReadOnlyList<ServerCorporateEvent> others, List<ServerCorporateEvent> answer, BrapiCollection brapi)
    {
        if (!BrapiDividendsFirst || answer.Count == 0 || BrapiKept.Read(brapi.Data) is null) return (answer, null);
        return DividendSourceReconciliationService.Admit(before, others, answer, settled: !string.IsNullOrWhiteSpace(stored?.ChosenSource));
    }

    private Task SaveDivergencesAsync(string clean, CorporateEventsCacheDocument? stored, IReadOnlyList<DividendDivergence>? divergences) =>
        _sharedMarketRepository is null || stored is null || divergences is null || divergences.SequenceEqual(stored.Divergences ?? [])
            ? Task.CompletedTask : _sharedMarketRepository.SaveDividendDivergencesAsync(clean, divergences, CancellationToken.None);

    private static string? OldestCash(IEnumerable<ServerCorporateEvent> events) =>
        events.Where(e => IsCashKind(e.Kind)).Select(e => e.ExDate).Min(StringComparer.Ordinal);
}
