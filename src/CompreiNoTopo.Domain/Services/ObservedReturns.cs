using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

public sealed record ReturnInput(string Month, decimal? Balance, decimal? Capital, decimal? Flow,
    decimal? WeightedFlow, decimal? Income, decimal? CdiPct, string? Gap, string Source,
    string? Estimate = null, string? FxEvidence = null)
{
    /// What CdiPct says besides its value. Absent: the rate of every day is published or, without a value, one is missing.
    /// Carried: the last published rate stands for the days after it. NoBusinessDay: there is no value because no business
    /// day has passed yet, which is not a missing rate.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CdiState { get; init; }
    public const string CarriedCdi = "carried_cdi", NoBusinessDay = "no_business_day";
}
public sealed record ReturnPoint(ReturnInput Input, decimal? ChangeBrl, decimal? ResultBrl, decimal? ReturnPct,
    decimal? LinkedPct, decimal? CommonPortfolioPct, decimal? CommonCdiPct, string? Gap,
    bool LinkedEstimate = false)
{
    public string Quality => ReturnPct == null ? "unavailable" : Input.Estimate != null ? "estimated" : "verified";
    public string LinkedQuality => LinkedPct == null ? "unavailable" : LinkedEstimate ? "estimated" : "verified";
}
public sealed record ReturnWindow(string From, string Through);
public sealed record ManagementPrimary(string Method, string Scope, string Series, string Month,
    decimal? ReturnPct, decimal? LinkedPct, string Quality, bool Provisional, string? ComparisonMethod,
    decimal? ComparisonPct, decimal? ComparisonLinkedPct)
{
    [NeutralName] public string NeutralScope => NeutralNames.Of(Scope);
}
public sealed record ReturnSeries(string Scope, string Key, List<ReturnPoint> Points, List<ReturnWindow> Windows);
public sealed record ReturnReport(string Version, string Revision, string Through, string Method, ReturnSeries Portfolio,
    List<ReturnSeries> Classes, List<ReturnSeries> Instruments, int QualityVersion = 0)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ManagementScope? ManagementScope { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DailyTwr? DailyTwr { get; init; }
    // A gap in the selected method must never silently change portfolio scope.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ManagementPrimary? PrimaryManagement
    {
        get
        {
            if (DailyTwr is { } daily)
            {
                if (daily.Months.LastOrDefault() is not { } m || m.Month != Through[..7]) return null;
                return new(daily.Method, daily.Scope, "dailyTwr", m.Month, m.ReturnPct, m.LinkedPct, m.Quality,
                    m.Provisional, "modified_dietz_monthly", m.DietzPct, m.DietzLinkedPct);
            }
            if (ManagementScope?.Months.LastOrDefault() is not { } old || old.Month != Through[..7]) return null;
            return new(Method, ManagementScope.Scope, "managementScope", old.Month, old.ReturnPct, old.LinkedPct,
                old.Quality, old.Provisional, null, null, null);
        }
    }
    [NeutralName] public IReadOnlyDictionary<string, string> NeutralSignals => NeutralNames.Signals;
    public string Quality => Portfolio.Points.LastOrDefault() is { } p && p.Input.Month == Through[..7]
        ? p.LinkedQuality : "unavailable";
}

public static class ObservedReturns
{
    // Management reporting only. Missing data on a business day is not a holiday.
    public static (DateOnly Day, decimal Rate)? PtaxSale(DateOnly trade, IReadOnlyDictionary<DateOnly, double>? rates)
    {
        if (rates == null) return null;
        var day = trade;
        while (!rates.ContainsKey(day) && !FixedIncomeYieldEngine.IsBusinessDay(day))
        {
            if (day == DateOnly.MinValue) return null;
            day = day.AddDays(-1);
        }
        return rates.TryGetValue(day, out var rate) && double.IsFinite(rate) && rate > 0 && rate < 1000000
            ? (day, (decimal)rate) : null;
    }
    // Reuse only the identical prefix. Any change invalidates all dependent points.
    public static ReturnSeries Link(string scope, string key, List<ReturnInput> input, ReturnSeries? previous = null)
    {
        var points = new List<ReturnPoint>();
        if (previous != null && previous.Scope == scope && previous.Key == key)
            foreach (var point in previous.Points)
            {
                if (points.Count >= input.Count || point.Input != input[points.Count]) break;
                points.Add(point);
            }
        foreach (var item in input.Skip(points.Count))
        {
            var prior = points.LastOrDefault();
            if (prior != null && DateOnly.ParseExact(prior.Input.Month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture).AddMonths(1)
                .ToString("yyyy-MM", CultureInfo.InvariantCulture) != item.Month)
                prior = null;
            decimal? start = prior == null ? 0m : prior.Input.Balance;
            var delta = item.Balance - start;
            var result = delta - item.Flow + item.Income;
            var basis = start + item.WeightedFlow;
            var gap = item.Gap ?? (item.Balance == null ? "missing_close" : start == null ? "missing_open" :
                result == null || basis == null ? "missing_flow" : basis <= 0 ? "nonpositive_base" : null);
            decimal? rate = gap == null ? result * 100m / basis : null;
            if (gap != null && item.Gap != null) result = null;
            // A fully redeemed investment has no monthly return while idle. Keep the
            // accumulated return, but do not add a month to the CDI comparison.
            var idle = scope == "instrument" && prior?.Input is { Balance: 0, Capital: 0 } &&
                item is { Source: "closed", Balance: 0, Capital: 0, Flow: 0, WeightedFlow: 0, Income: 0, Gap: null };
            decimal? linked = idle ? prior?.LinkedPct :
                rate == null || points.Count > 0 && prior?.LinkedPct == null ? null : Chain(prior?.LinkedPct, rate.Value);
            bool both = rate != null && item.CdiPct != null;
            points.Add(new(item, delta, result, rate, linked,
                both ? Chain(prior?.CommonPortfolioPct, rate!.Value) : null,
                both ? Chain(prior?.CommonCdiPct, item.CdiPct!.Value) : null, gap,
                item.Estimate != null || prior?.LinkedEstimate == true));
        }
        var windows = new List<ReturnWindow>();
        string? from = null;
        foreach (var point in points)
        {
            if (point.CommonPortfolioPct == null) { from = null; continue; }
            if (from != null && DateOnly.ParseExact(windows[^1].Through + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture)
                .AddMonths(1).ToString("yyyy-MM", CultureInfo.InvariantCulture) != point.Input.Month) from = null;
            if (from == null) { from = point.Input.Month; windows.Add(new(from, from)); }
            else windows[^1] = new(from, point.Input.Month);
        }
        return new(scope, key, points, windows);
    }

    public static PortfolioConsolidatedSummary Project(PortfolioConsolidatedSummary summary, ReturnReport report)
    {
        var points = report.Portfolio.Points;
        var latest = points.LastOrDefault();
        var window = report.Portfolio.Windows.LastOrDefault();
        var comparison = window == null ? [] : points.Where(p => string.CompareOrdinal(p.Input.Month, window.From) >= 0 &&
            p.CommonPortfolioPct.HasValue && p.CommonCdiPct.HasValue)
            .Select(p => new MonthlyProfitabilityPoint(p.Input.Month, p.Input.Month,
                (double)p.CommonPortfolioPct!.Value, (double)p.CommonCdiPct!.Value)).ToList();
        // Prefer an observed close. Only fill a missing mark from the same
        // revision and month, without changing the audited return inputs.
        var daily = report.DailyTwr?.Months.ToDictionary(m => m.Month);
        var wealth = new List<MonthlyWealthPoint>();
        foreach (var point in points)
        {
            var input = point.Input;
            var balance = input.Balance ?? daily?.GetValueOrDefault(input.Month)?.ClosingBalanceBrl;
            if (balance is decimal value && input.Capital is decimal cost)
                wealth.Add(new(input.Month, input.Month, (double)value, (double)cost));
        }
        // A report read back from storage has no days. What the summary already carries stays.
        if (report.DailyTwr is { Days: not null } series)
        {
            var indicators = WealthIndicators.From(series);
            summary = summary with
            {
                WealthPeak = indicators.Peak,
                MaxDrawdown = indicators.Drawdown,
                FromPeakPct = indicators.FromPeakPct
            };
        }
        return summary with
        {
            Returns = report,
            MonthlyHistory = wealth,
            MonthlyProfitability = comparison,
            TotalProfitabilityPct = latest?.Input.Month == report.Through[..7] ? (double?)latest.LinkedPct : null
        };
    }

    private static decimal Chain(decimal? before, decimal rate) =>
        ((1 + (before ?? 0) / 100m) * (1 + rate / 100m) - 1) * 100m;

    // The same short publication delay the daily series bridges.
    private const int CarriedCdiDays = 7;

    private static bool ValidCdi(double value) => double.IsFinite(value) && value > -100;

    /// Only the days after the last published rate repeat it. A day missing before it leaves the period without a value.
    private static (decimal? Pct, string? State) Cdi(DateOnly start, DateOnly end, IReadOnlyDictionary<DateOnly, double>? rates, DateOnly? published)
    {
        decimal factor = 1;
        var (observed, carried) = (false, false);
        for (var d = start; d <= end; d = d.AddDays(1))
        {
            if (!FixedIncomeYieldEngine.IsBusinessDay(d)) continue;
            if (rates?.TryGetValue(d, out var value) != true || !ValidCdi(value))
            {
                if (published is not { } latest || d.DayNumber - latest.DayNumber is not (> 0 and <= CarriedCdiDays)) return (null, null);
                value = rates![latest];
                carried = true;
            }
            observed = true;
            factor *= 1 + (decimal)value / 100m;
        }
        return observed ? ((factor - 1) * 100m, carried ? ReturnInput.CarriedCdi : null) : (null, ReturnInput.NoBusinessDay);
    }

    public static ReturnReport Build(IReadOnlyList<PortfolioTransaction> transactions, IReadOnlyList<PortfolioAsset> assets,
        DateOnly end, ConsolidationMarketContext? context, DividendsConsolidatedSummary income, ReturnReport? previous = null)
    {
        var through = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var active = transactions.Where(t => t.Status is not ("Cancelado" or "Cancelada" or "A Receber"))
            .Where(t => string.CompareOrdinal(t.Date, through) <= 0).DistinctBy(t => t.Id)
            .OrderBy(t => t.Date, StringComparer.Ordinal)
            .ThenBy(t => t.Type is "Compra" or "Aporte" ? 0 : t.Type is "Venda" or "Retirada" ? 2 : 1)
            // Reimports assign new document IDs. Use the stable source key for same-day
            // cash flows so decimal sums do not depend on randomly assigned IDs.
            .ThenBy(t => t.Type is "Compra" or "Aporte" or "Venda" or "Retirada"
                ? t.ExternalId : null, StringComparer.Ordinal)
            .ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
        static string Symbol(PortfolioTransaction t) => t.Ticker?.Trim().ToUpperInvariant() ?? "";
        var positions = assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var payments = income.Entries.Where(e => e.Status == "Pago").ToLookup(e => (e.Ticker, e.Date[..7]));
        var benchmarks = new Dictionary<string, (decimal? Pct, string? State)>();
        var rates = context?.HistoricalDailyCdiPct;
        var published = rates?.Where(r => ValidCdi(r.Value)).Max(r => (DateOnly?)r.Key);
        // The day each instrument was first bought. The CDI of its first month counts from it.
        var openings = new Dictionary<string, DateOnly?>();
        var series = new List<ReturnSeries>();
        var classes = new Dictionary<string, string>();
        var anchors = new Dictionary<string, List<TradeAnchor>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in active.GroupBy(Symbol).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var key = group.Key;
            var first = group.First();
            var cls = PortfolioConstants.NormalizeAssetClass(first.AssetClass);
            classes[key] = cls;
            // Quantity is plan units, not currency, when the plan quotes are known.
            var unitized = PlanQuotes.Unitized(context, key);
            var money = !unitized && cls is "Previdência / Outros" or "Renda Fixa";
            var listed = !money && !unitized && cls != "Tesouro";
            decimal pendingQuote = 0;
            var usd = PortfolioConstants.NormalizeCurrency(first.Currency, cls) == "USD";
            var invalid = key == "" || group.Select(t => t.CustomProductId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Take(2).Count() > 1 ||
                group.Any(t => !DateOnly.TryParseExact(t.Date, "yyyy-MM-dd", out _) ||
                PortfolioConstants.NormalizeAssetClass(t.AssetClass) != cls || PortfolioConstants.NormalizeCurrency(t.Currency, t.AssetClass) != PortfolioConstants.NormalizeCurrency(first.Currency, cls));
            var dated = group.Where(t => DateOnly.TryParseExact(t.Date, "yyyy-MM-dd", out _)).ToLookup(t => t.Date[..7]);
            var start = dated.Select(g => g.Key).Min(StringComparer.Ordinal) ?? through[..7];
            var month = DateOnly.ParseExact(start + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var opened = dated[start].Min(t => (DateOnly?)DateOnly.ParseExact(t.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture));
            openings[key] = opened;
            var inputs = new List<ReturnInput>();
            decimal quantity = 0;
            decimal? capital = 0;
            var split = false;
            var usdQuote = usd || cls == "Cripto" && !key.EndsWith("-BRL", StringComparison.Ordinal);
            // The declaration covers the market feed. Exchange files publish traded prices, so the
            // series decides: around a quantity event a traded price moves by the factor.
            var basis = listed && context?.SplitAdjustedCloses == true && context.RawCloseBasis != true &&
                context.RawCloseTickers?.Contains(key) != true &&
                // Without the feed the events of the ticker are unknown: the legacy rule applies.
                context.SplitFeedFailed?.Contains(key) != true
                ? CloseBasis.Resolve(context.MonthlyClosesByTicker?.GetValueOrDefault(key),
                    (context.CorporateSplitsByTicker?.GetValueOrDefault(key) ?? []).Select(e => (e.ExDate, e.Factor))
                    .Concat(group.Where(t => t.Type is "Desdobramento" or "Grupamento" && t.EventFactor is > 0 &&
                        DateOnly.TryParseExact(t.Date, "yyyy-MM-dd", out _)).Select(t => (
                        DateOnly.ParseExact(t.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                        t.Type == "Grupamento" && t.EventFactor > 1 ? 1 / t.EventFactor!.Value : t.EventFactor!.Value))),
                    !usdQuote)
                : null;
            var rawBasis = context?.RawCloseBasis == true || context?.RawCloseTickers?.Contains(key) == true ||
                basis == CloseBasis.Raw;
            var manualHistory = positionHistory(positions.GetValueOrDefault(key));
            static IEnumerable<PricingRevision> positionHistory(PortfolioAsset? asset) =>
                asset?.Pricing?.History.Where(r => r.Method == "manual" && r.ManualBrl >= 0 && r.ProductId == asset.CustomProductId) ?? [];

            var firstSplit = context?.CorporateSplitsByTicker?.GetValueOrDefault(key)?.Min(x => (DateOnly?)x.ExDate);
            // The same events the income book reads: a feed total that another source settled is not one more.
            var book = income.IncomeBook?.Rights.Where(r => r.Ticker == key).ToList() ?? [];
            var ledger = group.ToList();
            // Whoever sold on the ex-date still had the position when it opened.
            bool Held(DateOnly ex) => PortfolioProfitabilityEngine.ComputeQuantityUpToDate(ledger, ex) > 1e-8 ||
                PortfolioProfitabilityEngine.ComputeQuantityUpToDate(ledger, ex.AddDays(-1)) > 1e-8;
            bool Dated(HistoricalDividendEvent e) => book.Any(r => r.PaymentDateSource != null && r.Installment == e.Installment &&
                r.ExDate == e.ExDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) &&
                (string.IsNullOrWhiteSpace(e.EventId) ? r.UnitNative == e.AmountPerShare : r.EventId == e.EventId));
            var unverifiedEvent = context?.CorporateDividendsByTicker?.TryGetValue(key, out var corporate) == true &&
                CorporateDividendCanonicalizer.WithoutSettled(CorporateDividendCanonicalizer.Canonicalize(corporate, cls, key))
                    .Any(e => e.RecordDate == null && e.ExDate <= end && Held(e.ExDate) && !Dated(e));
            var incomplete = context?.IncomeUnavailable?.Contains(key) == true;
            var curve = group.Select(t => t.YieldCurve).Where(c => c != null).Distinct().ToArray();
            // Some products carry the contract only on the asset record.
            var assetCurve = curve.Length == 0 && money && positions.GetValueOrDefault(key)?.YieldCurve != null;
            if (assetCurve) curve = [positions[key].YieldCurve];
            var prefix = new List<PortfolioTransaction>();
            var trades = new List<TradeAnchor>();
            var ratesComplete = true;
            // The month's IPCA is published during the next one. Until then the contract accrues at the reference rate.
            var indexEstimated = false;
            var unmatchedWithdrawal = false;
            positions.TryGetValue(key, out var position);
            var paper = cls == "Renda Fixa" ? FixedIncomeYieldEngine.Contract(context?.Products, first.OwnerId,
                position?.CustomProductId ?? group.Select(t => t.CustomProductId).FirstOrDefault(id => id != null), key) : null;
            var eventsKnown = !listed || cls == "Cripto" || !incomplete &&
                context?.CorporateDividendsByTicker?.ContainsKey(key) == true;
            var unresolved = book.Any(r => r.Status is "review" or "missing_payment" or "missing_fx");
            var rightsByMonth = income.IncomeBook?.Rights.Where(r => r.Ticker == key && r.PaymentDate is { Length: >= 7 }).ToLookup(r => r.PaymentDate![..7]);
            var estimatedIncome = book.Where(r => r is { EstimatedTax: true, WithholdingNative: > 0, Status: "paid" })
                .Select(r => r.PaymentDate?[..7]).ToHashSet();
            // Without the declaration the basis of the closes is unknown and the legacy rule applies.
            var plan = basis != null
                ? SplitReconciliation.Resolve(dated.SelectMany(g => g).ToList(),
                    context!.CorporateSplitsByTicker?.GetValueOrDefault(key), end,
                    context.SplitCoverageFrom?.TryGetValue(key, out var feedFrom) == true ? feedFrom : null)
                : null;
            // The quote is in dollars even when the ledger is kept in reais.
            var quoteUsd = usdQuote;
            for (; month <= end; month = month.AddMonths(1))
            {
                var ym = month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                var last = ym == through[..7] ? end : month.AddMonths(1).AddDays(-1);
                if (!benchmarks.ContainsKey(ym)) benchmarks[ym] = Cdi(month, last, rates, published);
                decimal? flow = 0, weighted = 0;
                var rows = dated[ym];
                var opening = quantity;
                var fxRows = new List<string>();
                prefix.AddRange(rows);
                foreach (var t in rows)
                {
                    var qty = Math.Abs((decimal)(t.Quantity ?? 0));
                    var fees = Math.Abs((decimal)t.FeesBrl);
                    var buy = t.Type is "Compra" or "Aporte";
                    if (buy || t.Type is "Venda" or "Retirada")
                    {
                        decimal? amount = Math.Abs((decimal)t.TotalBrl);
                        var native = qty * (decimal)(t.UnitPrice ?? 0);
                        if (usd && t.Group != "Conversão" && t.ExternalId?.StartsWith("inv10:", StringComparison.Ordinal) == true)
                        {
                            var trade = DateOnly.ParseExact(t.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                            if (amount > 0 && PtaxSale(trade, context?.DailyPtaxSales) is { } quote)
                            {
                                amount = decimal.Round(amount.Value * quote.Rate, 2, MidpointRounding.AwayFromZero);
                                fxRows.Add(FormattableString.Invariant($"{t.Date}|{quote.Day:yyyy-MM-dd}|{quote.Rate}"));
                            }
                            else amount = null;
                        }
                        else if (usd && (native <= 0 || amount <= 0 || Math.Abs(amount.Value - native) < native * 0.05m))
                            amount = null; // No verified acquisition FX. A monthly close is not a trade rate.
                        var awaitingQuote = unitized && PlanQuotes.Pending(t);
                        if (awaitingQuote) pendingQuote += amount ?? 0;
                        else if (!money && qty == 0) invalid = true;
                        if (money && qty == 0) qty = Math.Abs((decimal)t.TotalBrl);
                        var net = t.Group == "Conversão" ? 0m : (buy ? amount : -amount) + fees;
                        flow += net;
                        var when = DateOnly.ParseExact(t.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                        var day = when.Day;
                        // A plan contribution buys at the closing quote and earns nothing that day.
                        var closing = unitized && (awaitingQuote || PlanQuotes.On(context, key, when) != null);
                        weighted += net * (buy && !closing ? last.Day - day + 1 : last.Day - day) / last.Day;
                        // The trade's own price values the position on that day. A conversion leg
                        // carries cost, not a price.
                        if (!money) trades.Add(new(t.Date, quantity, buy ? quantity + qty : quantity - qty,
                            t.Group == "Conversão" || amount is not > 0 || qty == 0 ? null : amount / qty));
                        if (buy) { capital += amount + fees; quantity += qty; }
                        else
                        {
                            if (!money && (quantity <= 0 || qty > quantity)) invalid = true;
                            capital = quantity > 0 ? capital * (quantity - qty) / quantity : null;
                            quantity -= qty;
                        }
                    }
                    else if (t.Type is "Desdobramento" or "Grupamento" or "Bonificação" or "Bonificacao")
                    {
                        split = true;
                        if (t.Type == "Grupamento") quantity = t.EventFactor is > 0 ? quantity * (decimal)(t.EventFactor > 1 ? 1 / t.EventFactor.Value : t.EventFactor.Value) : quantity - qty;
                        else quantity = t.EventFactor is > 0 ? quantity * (decimal)t.EventFactor.Value : quantity + qty;
                        if (quantity < 0) invalid = true;
                    }
                    else if (t.Type == FixedIncomeYieldEngine.Amortization && money && FixedIncomeYieldEngine.Amortizes(paper))
                    {
                        // Principal paid back is money leaving at the end of its day.
                        var repaid = Math.Abs((decimal)t.TotalBrl);
                        var settles = DateOnly.ParseExact(t.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture).Day;
                        flow -= repaid;
                        weighted -= repaid * (last.Day - settles) / last.Day;
                        // Beyond the principal it is income, and costs nothing more.
                        if (capital is { } cost) capital = Math.Max(0, cost - repaid);
                    }
                    else if (t.Type is not ("Dividendo" or "JCP" or "Rendimento")) invalid = true;
                }
                var paid = payments[(key, ym)].Sum(p => (decimal)p.NetTotalBrl);
                var source = "missing";
                decimal? balance = null;
                var restated = false;
                var closingDate = last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var datedManual = money ? manualHistory.Where(r => r.AsOf == closingDate).MaxBy(r => r.Version) : null;
                if (!money && quantity == 0 && pendingQuote == 0) { balance = 0; source = "closed"; }
                else if (datedManual?.ManualBrl is double manual && position?.Pricing?.AsOf != closingDate)
                {
                    balance = (decimal)manual;
                    source = "manual_history";
                }
                else if (last == end && position?.Pricing is { ValueBrl: { } value } pricing &&
                    pricing.Method != "last_quote" && pricing.AsOf.StartsWith(ym, StringComparison.Ordinal) &&
                    (pricing.Method != "manual" || pricing.AsOf == closingDate) &&
                    (money || Math.Abs((decimal)position.Quantity - quantity) < 0.000001m))
                {
                    balance = (decimal)value; source = pricing.Method;
                }
                else if (money && curve.Length == 1 && curve[0] is { } terms && AssetPricing.Valid(terms) &&
                    position?.Pricing?.Version is not > 0 && position?.ManualBalanceBrl == null &&
                    position?.Pricing?.Reason != "matured")
                {
                    if (!invalid && terms.CurveType != "prefixado")
                    {
                        var initial = DateOnly.ParseExact(first.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                        for (var day = month; day <= last; day = day.AddDays(1))
                            if (day > initial && FixedIncomeYieldEngine.IsBusinessDay(day) &&
                               context?.HistoricalDailyCdiPct?.ContainsKey(day) != true) ratesComplete = false;
                        if (terms.CurveType == "ipca_plus")
                        {
                            // A hole before the last published month is missing data. Only the unpublished tail is estimated.
                            var index = context?.HistoricalMonthlyIpcaPct;
                            var known = index?.Keys.Where(m => double.IsFinite(index[m])).DefaultIfEmpty().Max() ?? default;
                            indexEstimated = false;
                            for (var m = new DateOnly(initial.Year, initial.Month, 1); m <= last; m = m.AddMonths(1))
                                if (index?.TryGetValue((m.Year, m.Month), out var pct) == true && double.IsFinite(pct)) continue;
                                else if ((m.Year, m.Month).CompareTo(known) < 0 || index is not { Count: > 0 }) ratesComplete = false;
                                else indexEstimated = true;
                        }
                    }
                    if (ratesComplete)
                    {
                        var accrued = FixedIncomeYieldEngine.ComputeDetailedAccrual(prefix, terms, last,
                            ipcaAnnualPct: context?.IpcaAnnualPct ?? FixedIncomeYieldEngine.DefaultIpcaAnnualPct,
                            historicalDailyCdiPct: terms.CurveType == "prefixado" ? null : context?.HistoricalDailyCdiPct,
                            historicalMonthlyIpcaPct: terms.CurveType == "ipca_plus" ? context?.HistoricalMonthlyIpcaPct : null,
                            bankMarks: context?.BankMarks, paysInterest: FixedIncomeYieldEngine.PaysInterest(paper),
                            amortizes: FixedIncomeYieldEngine.Amortizes(paper));
                        if (FixedIncomeYieldEngine.BlocksValuation(accrued.UnmatchedWithdrawalBrl, prefix))
                        { invalid = true; unmatchedWithdrawal = true; }
                        balance = (decimal)accrued.GrossBalanceBrl;
                        capital = (decimal)accrued.RemainingPrincipalBrl;
                        source = "contract_curve";
                    }
                }
                else if (unitized)
                {
                    // No quote in the month means no observed close. Do not interpolate.
                    if (PlanQuotes.Latest(context, key, last, month) is { } quote)
                    {
                        balance = quantity * quote.Quote + pendingQuote;
                        source = "plan_quote";
                    }
                }
                else if (!money)
                {
                    var prices = listed ? context?.MonthlyClosesByTicker : context?.HistoricalMonthlyTreasuryPu;
                    if (prices?.TryGetValue(key, out var closes) == true && closes.TryGetValue(ym, out var price) && price > 0 && double.IsFinite(price))
                    {
                        var foreign = listed ? quoteUsd : usd;
                        decimal? currency = foreign ? context?.MonthlyUsdBrl?.TryGetValue(ym, out var fx) == true && fx > 0 ? (decimal)fx : null : 1m;
                        // An adjusted close equals the raw price divided by every later factor.
                        // The ledger changes the quantity only when the event is posted.
                        var factor = 1m;
                        if (listed && basis == CloseBasis.Adjusted && plan is { Reconciled: true })
                            foreach (var item in plan.Pending.Concat(plan.Later ?? []).Where(p => p.Applied > last)) factor *= item.Factor;
                        restated = factor != 1m;
                        balance = quantity * factor * (decimal)price * currency;
                        source = foreign ? "close_fx" : "close";
                    }
                }
                if (listed && usd && quantity > 0 && source == "missing" &&
                    context?.SupplementalUsdCloses?.TryGetValue((key, ym), out var rawPrice) == true &&
                    context.MonthlyUsdBrl?.TryGetValue(ym, out var rateUsd) == true && rateUsd > 0 && double.IsFinite(rateUsd))
                {
                    balance = quantity * (decimal)rawPrice * (decimal)rateUsd;
                    source = "supplemental_close_fx";
                }
                if ((cls is "FIIs" or "Ações BR") && !usd && quantity > 0 && source == "missing" &&
                    context?.EstimatedMonths?.GetValueOrDefault((key, ym)) is { } spot)
                {
                    balance = quantity * spot.Close;
                    source = "b3_documented";
                }
                if (invalid) balance = null;
                if (money && position?.Pricing?.Reason == "contract_conflict") { invalid = true; balance = null; }
                if (money && source == "curve" && position != null) capital = (decimal)position.InvestedBrl;
                if (money && source == "manual" && position != null) capital = (decimal)position.InvestedBrl;
                var covered = !listed || cls == "Cripto" || (context?.IncomeMonths == null ? eventsKnown :
                    context.IncomeMonths.TryGetValue(key, out var months) && months.Contains(ym) && !incomplete);
                var proof = context?.EstimatedMonths?.GetValueOrDefault((key, ym));
                var verifiedClose = proof != null && (source is "close" or "b3_documented" or "closed") && balance == quantity * proof.Close;
                var priorProof = context?.EstimatedMonths?.GetValueOrDefault((key, month.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture)));
                var verifiedOpening = rawBasis || opening == 0 || priorProof != null && inputs.LastOrDefault()?.Balance == opening * priorProof.Close;
                var corroborated = !covered && (cls is "FIIs" or "Ações BR") && verifiedClose && verifiedOpening && !unresolved && !unverifiedEvent &&
                    last.Day == DateTime.DaysInMonth(last.Year, last.Month) &&
                    rightsByMonth != null && proof!.Matches(rightsByMonth[ym], paid);
                var unknownIncome = (!covered && !corroborated) || unresolved || unverifiedEvent;
                // A plan states its quote and its units together, so a change of units leaves no doubt about the basis.
                var ambiguousSplit = unitized ? false : plan == null ? (firstSplit <= last || split) && !rawBasis && !verifiedClose
                    // A traded price needs no factor, only the ledger entry that changes the quantity.
                    : (basis == CloseBasis.Raw ? plan.Missing?.Any(d => d <= last) == true : !plan.Reconciled || basis == CloseBasis.Unknown) && !verifiedClose;
                if (ambiguousSplit && source is "close" or "close_fx") balance = null;
                var cdi = ym != start ? benchmarks[ym] : opened is { } from ? Cdi(from, last, rates, published) : default;
                var gap = unmatchedWithdrawal || money && last == end && position?.Pricing?.Reason == "unmatched_withdrawal" ? "unmatched_withdrawal" : invalid ? "unsupported_book" : rows.Any(t => t.Group == "Conversão") ? "conversion_basis" : ambiguousSplit ? "split_basis" : balance == null ? "missing_close" : capital == null ? "missing_cost" :
                    unknownIncome ? "income_coverage" : paid != 0 && listed && !rawBasis && !corroborated ? "unknown_basis" : null;
                if (opening == 0 && quantity == 0 && !rows.Any() && paid == 0 && !money) continue;
                // Mark a confirmed empty month in the input itself. This also invalidates
                // cached prefixes that previously broke the chain at the first idle month.
                if (cls == "Renda Fixa" && source == "contract_curve" && gap == null && !rows.Any() &&
                    balance == 0 && capital == 0 && paid == 0 && inputs.LastOrDefault() is { Balance: 0, Capital: 0 })
                    source = "closed";
                var estimate = corroborated ? (cls == "FIIs" ? "distribution" : "equity_income") : fxRows.Count > 0 ? "ptax" : restated ? "split_adjusted" : source == "supplemental_close_fx" ? "market" : estimatedIncome.Contains(ym) ? "tax" :
                    source == "contract_curve" && indexEstimated ? "estimated_ipca" :
                    source == "contract_curve" && assetCurve ? "asset_curve" : source is "contract_curve" or "curve" ? "curve" : null;
                inputs.Add(new(ym, balance, capital, flow, weighted, unknownIncome ? null : paid, cdi.Pct, gap, source,
                    estimate, fxRows.Count == 0 ? null : string.Join(";", fxRows))
                { CdiState = cdi.State });
            }
            series.Add(Link("instrument", key, inputs, previous?.Instruments.Find(s => s.Key == key)));
            if (trades.Count > 0) anchors[key] = trades;
        }

        DateOnly MonthEnd(DateOnly day) => new DateOnly(day.Year, day.Month, 1).AddMonths(1).AddDays(-1) is var last && last < end ? last : end;
        ReturnSeries Aggregate(string scope, string name, IReadOnlyCollection<ReturnSeries> members, ReturnSeries? old)
        {
            var inputs = new List<ReturnInput>();
            // The earliest purchase of the members opens the group.
            var opened = members.Min(s => openings[s.Key]);
            foreach (var g in members.SelectMany(s => s.Points).Select(p => p.Input).GroupBy(i => i.Month).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                decimal? Sum(Func<ReturnInput, decimal?> get) => g.Any(i => get(i) == null) ? null : g.Sum(i => get(i));
                var cdi = inputs.Count > 0 ? benchmarks[g.Key] : opened is { } day ? Cdi(day, MonthEnd(day), rates, published) : default;
                inputs.Add(new(g.Key, Sum(i => i.Balance), Sum(i => i.Capital), Sum(i => i.Flow), Sum(i => i.WeightedFlow),
                    Sum(i => i.Income), cdi.Pct, g.Select(i => i.Gap).FirstOrDefault(r => r != null), "aggregate",
                    g.Any(i => i.Estimate == "ptax") ? "ptax" : g.Select(i => i.Estimate).FirstOrDefault(x => x != null))
                { CdiState = cdi.State });
            }
            return Link(scope, name, inputs, old);
        }
        var byClass = series.GroupBy(s => classes[s.Key]).Select(g => Aggregate("class", g.Key, [.. g], previous?.Classes.Find(c => c.Key == g.Key))).ToList();
        var portfolio = Aggregate("portfolio", "BRL", series, previous?.Portfolio);
        // Orphan positions must not silently disappear from the scope.
        var orphan = assets.Any(a => !classes.ContainsKey(a.Ticker.ToUpperInvariant()));
        if (orphan)
        {
            var missing = portfolio.Points.Select(p => p.Input with { Balance = null, Gap = "unsupported_book" }).ToList();
            if (missing.Count == 0) missing.Add(new(through[..7], null, null, null, null, null, null, "unsupported_book", "aggregate"));
            portfolio = Link("portfolio", "BRL", missing);
        }
        var management = ManagementScope.Build(series, portfolio, active, positions, context, income, end);
        var (held, resolved) = ManagementInstruments.Build(series, active, positions, context, income, end, anchors);
        management = management with { Instruments = held, Classes = ManagementClasses.Build(resolved, classes) };
        var daily = orphan ? null : DailyTwr.Build(active, end, context, income, closingPositions: positions);
        var revision = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            daily == null ? JsonSerializer.SerializeToUtf8Bytes(new { through, series, byClass, portfolio, management }, NeutralNames.Revision)
                : JsonSerializer.SerializeToUtf8Bytes(new { through, series, byClass, portfolio, management, daily }, NeutralNames.Revision)));
        return new("returns.v1", revision, through, "modified_dietz_monthly", portfolio, byClass, series, QualityVersion: 1)
        { ManagementScope = management, DailyTwr = daily };
    }
}
