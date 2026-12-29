using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

public sealed record DailyTwrMonth(string Month, decimal? ReturnPct, decimal? LinkedPct, decimal? DietzPct,
    bool Provisional, Dictionary<string, int> Estimates, Dictionary<string, int> Blockers)
{
    public string Quality => ReturnPct.HasValue ? "estimated" : "unavailable";
    // End-of-day position value after external flows. Cash distributions are
    // included in performance, never reinvested in the closing holdings.
    public decimal? ClosingBalanceBrl { get; init; }
    public decimal? PerformanceBalanceBrl { get; init; }
    public double? IpcaPct { get; init; }
    public decimal? DietzLinkedPct { get; init; }
    public DateOnly[] MissingCdiDates { get; init; } = [];
    public PaymentComparison? PaymentComparison { get; init; }
}

public sealed record DailyTwr(string RdbSource, List<DailyTwrMonth> Months)
{
    public string Method => "daily_twr";
    public string Scope => "portfolio_including_rdb";
    public bool ManagementOnly => true;
    public DateOnly? LastQuoteDate { get; init; }
    public DateOnly? LastPtaxDate { get; init; }
    public DateOnly? LastCdiDate { get; init; }
    public DateOnly? ReferencePaymentsThrough { get; init; }
    public Dictionary<string, decimal>? ClosingAdjustmentsBrl { get; init; }

    private sealed class Holding
    {
        public decimal Units, Value, Rate, Buy, Sell;
        public DateOnly? LastPrice;
        // What the last close had at the ledger cost, for want of any price yet.
        public decimal CostUnits, Cost;
    }

    // The caller supplies ordered, active transactions. No cash account is assumed.
    public static DailyTwr? Build(IReadOnlyList<PortfolioTransaction> rows, DateOnly end,
        ConsolidationMarketContext? market, DividendsConsolidatedSummary income,
        IReadOnlyDictionary<(string Owner, string Symbol, DateOnly Day), decimal>? investorBalances = null,
        IReadOnlyDictionary<string, PortfolioAsset>? closingPositions = null)
    {
        if (market?.DailyBrlPrices is not { Count: > 0 } prices || rows.Count == 0 ||
            rows.Any(t => t.OwnerId != rows[0].OwnerId || !DateOnly.TryParseExact(t.Date, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var when) || when > end)) return null;
        investorBalances ??= market.InvestorRdbBalances;
        var reference = market.InvestorPayments?.OwnerId == rows[0].OwnerId ? market.InvestorPayments : null;
        var book = income;
        if (reference != null) income = reference.Select(rows[0].OwnerId, income);
        var comparisons = reference?.Compare(book, end);
        rows = market.InvestorConversions?.Project(rows) ?? rows;
        var inv = CultureInfo.InvariantCulture;
        var trades = rows.ToLookup(t => DateOnly.ParseExact(t.Date, "yyyy-MM-dd", inv));
        var payments = income.Entries.Where(e => e.Status == "Pago").GroupBy(e => e.Id).ToArray();
        var paid = payments.Select(g => g.First()).ToLookup(e => e.Date);
        var conflicts = payments.Where(g => g.Distinct().Skip(1).Any()).SelectMany(g => g).Select(e => e.Date).ToHashSet();
        var rdb = rows.Where(t => ManagementScope.Deferred(t.Ticker?.Trim())).ToArray();
        var source = rdb.Length == 0 ? "none" : rdb.All(t => t.ExternalId?.StartsWith("inv10:", StringComparison.Ordinal) == true)
            ? "investidor10" : "ledger";
        var positions = new Dictionary<string, Holding>();
        var adjustments = new Dictionary<string, decimal>();
        var marks = market.BankMarks?.Where(m => m.Owner == rows[0].OwnerId).ToDictionary(m => (m.Symbol, m.Day));
        var bankSymbols = rows.Where(t => t.ExternalId?.StartsWith("nubank-rdb:", StringComparison.Ordinal) == true)
            .Select(t => t.Ticker).ToHashSet();
        var months = new List<DailyTwrMonth>();
        var first = trades.Min(g => g.Key);
        DateOnly? quoteDate = null, fxDate = null;
        var cdiDate = market.HistoricalDailyCdiPct?.Where(p => p.Key <= end && double.IsFinite(p.Value))
            .Max(p => (DateOnly?)p.Key);
        decimal previous = 0;
        decimal? linked = 1;
        decimal? dietzLinked = 1;
        bool invalid = false;
        for (var start = new DateOnly(first.Year, first.Month, 1); start <= end; start = start.AddMonths(1))
        {
            var last = start.AddMonths(1).AddDays(-1);
            var through = last > end ? end : last;
            var estimates = new Dictionary<string, int> { ["known_payments_only"] = 1 };
            if (reference != null && start <= reference.Through && through >= reference.From)
                estimates["investidor10_payments"] = 1;
            var blockers = new Dictionary<string, int>();
            var missingDates = new SortedSet<DateOnly>();
            void Flag(string key) => estimates[key] = estimates.GetValueOrDefault(key) + 1;
            void Block(string key)
            {
                blockers[key] = blockers.GetValueOrDefault(key) + 1;
                invalid = true;
            }
            if (invalid) Block("invalid_opening");
            var opening = previous;
            var exposed = false;
            decimal factor = 1, flow = 0, weighted = 0, receipts = 0;
            for (var day = start < first ? first : start; day <= through; day = day.AddDays(1))
            {
                var iso = day.ToString("yyyy-MM-dd", inv);
                if (conflicts.Contains(iso)) Block("income_conflict");
                decimal buys = 0, sales = 0, conversions = 0;
                // The ledger carries tax cost through a conversion. Until the receipt trades,
                // transfer the previous marked value, independently of the accounting basis.
                var legs = trades[day].Where(t => t.Group == "Conversão").ToArray();
                decimal? transferred = null;
                if (legs.Length != 0)
                {
                    var outgoing = legs.FirstOrDefault(t => t.Type == "Venda");
                    var incoming = legs.FirstOrDefault(t => t.Type == "Compra");
                    if (legs.Length == 2 && outgoing is { Quantity: > 0, Ticker: not null } &&
                        incoming is { Quantity: > 0, Ticker: not null } &&
                        !string.Equals(outgoing.Ticker, incoming.Ticker, StringComparison.OrdinalIgnoreCase) &&
                        positions.TryGetValue(outgoing.Ticker.Trim().ToUpperInvariant(), out var before) &&
                        before.Units >= (decimal)outgoing.Quantity.Value)
                        transferred = before.Value * (decimal)outgoing.Quantity.Value / before.Units;
                    else Block("unpaired_conversion");
                }
                foreach (var t in trades[day])
                {
                    var key = t.Ticker?.Trim().ToUpperInvariant();
                    if (string.IsNullOrEmpty(key)) { Block("missing_symbol"); continue; }
                    if (!positions.TryGetValue(key, out var h)) positions[key] = h = new();
                    var q = Math.Abs((decimal)(t.Quantity ?? 0));
                    if (t.Type is "Desdobramento" or "Bonificação" or "Bonificacao" or "Grupamento")
                    {
                        var scale = (decimal)(t.EventFactor ?? 0);
                        var group = t.Type == "Grupamento";
                        var units = h.Units;
                        h.Units = scale > 0 ? h.Units * (group && scale > 1 ? 1 / scale : scale)
                            : h.Units + (group ? -q : q);
                        if (h.Units <= 0) Block("invalid_event");
                        else if (units > 0) h.CostUnits *= h.Units / units;
                        continue;
                    }
                    var buy = t.Type is "Compra" or "Aporte";
                    if (!buy && t.Type is not ("Venda" or "Retirada")) { Block("unsupported_flow"); continue; }
                    var amount = Math.Abs((decimal)t.TotalBrl);
                    var conversion = t.Group == "Conversão";
                    if (t.Currency == "USD" && !conversion)
                    {
                        if (t.ExternalId?.StartsWith("inv10:", StringComparison.Ordinal) != true ||
                            ObservedReturns.PtaxSale(day, market.DailyPtaxSales) is not { } fx)
                        { Block("missing_fx"); continue; }
                        amount = decimal.Round(amount * fx.Rate, 2, MidpointRounding.AwayFromZero);
                        Flag("ptax");
                        if (fxDate == null || fx.Day > fxDate) fxDate = fx.Day;
                    }
                    else if (t.Currency is not ("BRL" or "USD")) { Block("unsupported_currency"); continue; }
                    var fee = Math.Abs((decimal)t.FeesBrl);
                    if (conversion) conversions += buy ? amount : -amount;
                    else if (buy) buys += amount + fee;
                    else sales += amount - fee;
                    if (ManagementScope.Deferred(key))
                    {
                        if (t.YieldCurve is not { CurveType: "pct_cdi", RateValue: > 0 } curve ||
                            h.Rate != 0 && h.Rate != (decimal)curve.RateValue)
                        { Block("rdb_curve"); continue; }
                        h.Rate = (decimal)curve.RateValue;
                        if (buy) h.Buy += amount; else h.Sell += amount;
                        continue;
                    }
                    if (q == 0) { Block("missing_units"); continue; }
                    if (buy)
                    {
                        h.Value += conversion ? transferred ?? 0 : amount;
                        h.Units += q;
                        if (conversion && !prices.ContainsKey((key, day))) Flag("conversion_mark");
                    }
                    else
                    {
                        if (q > h.Units)
                        {
                            if (t.Currency == "USD" && t.ExternalId?.StartsWith("inv10:", StringComparison.Ordinal) == true &&
                                t.UnitPrice > 0 && h.Units > 0 &&
                                Math.Abs(h.Units * (decimal)t.UnitPrice.Value - Math.Abs((decimal)t.TotalBrl)) <= 0.01m)
                            { q = h.Units; Flag("rounded_exit"); }
                            else { Block("oversold"); continue; }
                        }
                        h.Value = h.Value * (h.Units - q) / h.Units;
                        h.Units -= q;
                        if (h.Units == 0) h.LastPrice = null;
                    }
                }
                if (Math.Abs(conversions) > 0.01m) Block("unpaired_conversion");
                // The first price of a position held at cost restates its opening. What it gained or lost
                // before that has no day: it goes to the balance as an entry, never to the return of this one.
                decimal restated = 0;
                if (market.UnreleasedPrices is { } unreleased)
                    foreach (var (key, h) in positions)
                        if (h.CostUnits > 0 && unreleased.Contains(key) &&
                            prices.TryGetValue((key, day), out var opened) && opened > 0)
                        {
                            restated += h.CostUnits * opened - h.Cost;
                            h.CostUnits = 0;
                            Flag("price_basis");
                        }
                decimal close = 0;
                foreach (var (key, h) in positions)
                {
                    if (h.Rate > 0)
                    {
                        decimal declared = 0;
                        var snapshot = !bankSymbols.Contains(key) && investorBalances != null &&
                            investorBalances.TryGetValue((rows[0].OwnerId, key, day), out declared);
                        if (!snapshot && h.Value == 0 && h.Buy == 0 && h.Sell == 0) continue;
                        double rate = 0;
                        if (market.HistoricalDailyCdiPct?.TryGetValue(day, out rate) != true || !double.IsFinite(rate))
                        {
                            rate = 0;
                            if (h.Value > 0 && FixedIncomeYieldEngine.IsBusinessDay(day))
                            {
                                missingDates.Add(day);
                                Flag("missing_cdi");
                                // Only bridge a short publication delay in the management series.
                                if (!snapshot && cdiDate is { } published &&
                                    day.DayNumber - published.DayNumber is > 0 and <= 7)
                                {
                                    if (bankSymbols.Contains(key))
                                    {
                                        rate = (Math.Pow(1 + market.CdiAnnualPct * (double)h.Rate / 10000, 1d / 252) - 1) * 10000 / (double)h.Rate;
                                        Flag("estimated_cdi");
                                    }
                                    else { rate = market.HistoricalDailyCdiPct![published]; Flag("carried_cdi"); }
                                }
                            }
                        }
                        h.Value = RdbDaily.Close(h.Value, h.Buy, h.Sell, (decimal)rate, h.Rate, out var excess);
                        if (snapshot)
                        {
                            if (declared < 0) Block("invalid_snapshot");
                            else { h.Value = declared; Flag("investidor10_balance"); }
                        }
                        if (excess) Flag("rdb_excess_redemption");
                        if (marks?.TryGetValue((key, day), out var mark) == true)
                        {
                            h.Value = (decimal)mark.Gross;
                            Flag("bank_statement");
                        }
                        h.Buy = h.Sell = 0;
                        Flag("rdb_gross_cdi");
                    }
                    else if (h.Units <= 0)
                    {
                        h.CostUnits = 0;
                        continue;
                    }
                    else if (prices.TryGetValue((key, day), out var price) && price > 0)
                    {
                        h.Value = h.Units * price;
                        h.LastPrice = day;
                        quoteDate = day;
                    }
                    else
                    {
                        Flag(h.LastPrice == null ? "ledger_cost" : "carried_price");
                        if (h.LastPrice == null) (h.CostUnits, h.Cost) = (h.Units, h.Value);
                        if (h.LastPrice is { } lastPrice && day.DayNumber - lastPrice.DayNumber > 7)
                            Flag("price_older_than_week");
                    }
                    // Reconcile the end snapshot separately. A change of price
                    // basis is neither a cash flow nor a one-day investment gain.
                    if (day == end && closingPositions?.TryGetValue(key, out var position) == true &&
                       position.OwnerId == rows[0].OwnerId && position.Pricing?.ValueBrl is > 0 &&
                       string.CompareOrdinal(position.Pricing.AsOf.Split('T')[0], iso) <= 0 &&
                       position.BalanceBrl > 0 && double.IsFinite(position.BalanceBrl))
                    {
                        var actual = (decimal)position.BalanceBrl;
                        if (actual != h.Value) adjustments[key] = actual - h.Value;
                    }
                    close += h.Value;
                }
                var cash = paid[iso].Sum(e => (decimal)e.NetTotalBrl);
                var entries = buys + restated;
                var basis = previous + entries;
                if (basis > 0)
                {
                    exposed = true;
                    if (close + sales + cash < 0) Block("negative_nav");
                    else factor *= (close + sales + cash) / basis;
                }
                else if (close + sales + cash != 0) Block("missing_basis");
                previous = close;
                receipts += cash;
                flow += entries - sales;
                weighted += (entries * (through.Day - day.Day + 1) - sales * (through.Day - day.Day)) / through.Day;
            }
            if (!exposed) blockers["no_exposure"] = 1;
            if (invalid || !exposed) linked = null;
            linked *= factor;
            decimal? dietz = invalid || opening + weighted <= 0 ? null : (previous - opening - flow + receipts) * 100 / (opening + weighted);
            dietzLinked *= 1 + dietz / 100;
            months.Add(new(start.ToString("yyyy-MM", inv), invalid || !exposed ? null : (factor - 1) * 100, (linked - 1) * 100,
                dietz, through < last, estimates, blockers)
            {
                PerformanceBalanceBrl = invalid || !exposed ? null : previous,
                ClosingBalanceBrl = invalid || !exposed ? null :
                        through == end && adjustments.Count > 0 ? decimal.Round(previous + adjustments.Values.Sum(), 2) : previous,
                IpcaPct = start >= first && through == last &&
                        market.HistoricalMonthlyIpcaPct?.TryGetValue((start.Year, start.Month), out var ipca) == true &&
                        double.IsFinite(ipca) && ipca > -100 ? ipca : null,
                DietzLinkedPct = (dietzLinked - 1) * 100,
                MissingCdiDates = missingDates.ToArray(),
                PaymentComparison = comparisons?.GetValueOrDefault(start.ToString("yyyy-MM", inv))
            });
        }
        return new(source, months)
        {
            LastQuoteDate = quoteDate,
            LastPtaxDate = fxDate,
            ClosingAdjustmentsBrl = adjustments.Count > 0 ? adjustments : null,
            LastCdiDate = cdiDate,
            ReferencePaymentsThrough = reference?.Through
        };
    }
}
