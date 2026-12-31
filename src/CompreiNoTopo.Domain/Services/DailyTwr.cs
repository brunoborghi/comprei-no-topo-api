using System.Globalization;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

public sealed record DailyTwrMonth(string Month, decimal? ReturnPct, decimal? LinkedPct, decimal? DietzPct,
    bool Provisional, Dictionary<string, int> Estimates, Dictionary<string, int> Blockers)
{
    public string Quality => !ReturnPct.HasValue ? "unavailable" : Estimates.Count == 0 && Blockers.Count == 0 ? "verified" : "estimated";
    // End-of-day position value after external flows. Cash distributions are
    // included in performance, never reinvested in the closing holdings.
    public decimal? ClosingBalanceBrl { get; init; }
    public decimal? PerformanceBalanceBrl { get; init; }
    public double? IpcaPct { get; init; }
    public decimal? DietzLinkedPct { get; init; }
    // Marks backed by a document: a proof or a bank statement. They never lower the quality.
    public Dictionary<string, int> Evidence { get; init; } = [];
    public DateOnly[] MissingCdiDates { get; init; } = [];
    public PaymentComparison? PaymentComparison { get; init; }
}

public sealed record DailyTwr(string RdbSource, List<DailyTwrMonth> Months)
{
    public string Method => "daily_twr";
    public string Scope => "portfolio_including_rdb";
    [NeutralName] public string NeutralScope => NeutralNames.Of(Scope);
    [NeutralName] public string FixedIncomeSource => RdbSource;
    public bool ManagementOnly => true;
    public DateOnly? LastQuoteDate { get; init; }
    // End of the loaded series, not the rate of the last purchase.
    public DateOnly? LastPtaxDate { get; init; }
    public DateOnly? LastCdiDate { get; init; }
    public DateOnly? ReferencePaymentsThrough { get; init; }
    public Dictionary<string, decimal>? ClosingAdjustmentsBrl { get; init; }
    // Published in its own document. It never enters the report or its revision.
    // Null when the report was read back from storage.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<WealthDay>? Days { get; init; }

    private sealed class Holding
    {
        public decimal Units, Value, Rate, Buy, Sell;
        // Plan contributions still waiting for the month's quote, at face value.
        public decimal Cash;
        public DateOnly? LastPrice;
        // Sessions of its own market since that price.
        public int Stale;
        // Fixed income chosen by its contract, not by its name: it accrues on these terms.
        public YieldCurveConfig? Curve;
        // The contract the position was entered under. An income row may not repeat it.
        public string? Product;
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
        var quotes = market.PlanQuotes;
        var plans = quotes?.Keys.Select(k => k.Symbol).ToHashSet() ?? [];
        var bankSymbols = rows.Where(t => t.ExternalId?.StartsWith("nubank-rdb:", StringComparison.Ordinal) == true)
            .Select(t => t.Ticker).ToHashSet();
        // A contract speaks for the ticker it was registered under, when it is the only one with that id.
        var contracts = (market.Products ?? []).Where(p => p.OwnerId == rows[0].OwnerId).ToLookup(p => p.Id);
        YieldCurveConfig? Agreed(string? id, string key) =>
            id != null && contracts[id].Take(2).ToArray() is [var one] &&
            string.Equals(one.Code.Trim(), key, StringComparison.OrdinalIgnoreCase) &&
            new YieldCurveConfig(one.CurveType, one.RateValue) is var terms && AssetPricing.Valid(terms) ? terms : null;
        // A security with a market price is marked to it, whatever its contract says.
        var priced = prices.Keys.Select(k => k.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The market of an asset decides which days have a session: every day for a coin,
        // weekdays in dollars, the calendar of B3 for what it lists, Brazilian business days for the rest.
        HashSet<string> Symbols(Func<PortfolioTransaction, bool> match) =>
            rows.Where(match).Select(t => t.Ticker?.Trim().ToUpperInvariant() ?? "").ToHashSet();
        var coins = Symbols(t => PortfolioConstants.NormalizeAssetClass(t.AssetClass) == "Cripto");
        var foreign = Symbols(t => t.Currency == "USD");
        var listed = Symbols(t => t.Currency == "BRL" && PortfolioConstants.NormalizeAssetClass(t.AssetClass)
            is "Ações BR" or "FIIs" or "ETFs" or "BDRs" or PortfolioConstants.ListedFunds);
        bool Session(string key, DateOnly day) => coins.Contains(key) ||
            (foreign.Contains(key) ? day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
                : market.ExchangeSessions is { } exchange && listed.Contains(key) ? exchange.On(day) != null
                : FixedIncomeYieldEngine.IsBusinessDay(day));
        // The month a right still waits in, and the tickers whose income nobody collected in full.
        var waiting = (income.IncomeBook?.Rights ?? []).Concat(income.IncomeBook?.Unresolved ?? [])
            .Where(r => r.Status is "missing_payment" or "missing_fx" or "review")
            .Select(r => (Month: ManagementIncome.Placed(r)?[..7], Symbol: r.Ticker.Trim().ToUpperInvariant())).ToHashSet();
        var uncollected = Symbols(t => PortfolioConstants.NormalizeAssetClass(t.AssetClass) is not
            ("Renda Fixa" or "Tesouro" or "Previdência / Outros" or "Cripto"));
        uncollected.RemoveWhere(k => (market.IncomeUnavailable?.Contains(k) != true || market.IncomeDoubts?.ContainsKey(k) == true) &&
            market.SplitFeedFailed?.Contains(k) != true &&
            (market.CorporateDividendsByTicker?.ContainsKey(k) == true || market.SplitCoverageFrom?.ContainsKey(k) == true));
        // What the archive did not confirm is in doubt in the month it was paid, for whoever had the right to it.
        foreach (var (ticker, doubts) in market.IncomeDoubts ?? new Dictionary<string, IReadOnlyList<IncomeDoubt>>())
        {
            var symbol = ticker.Trim().ToUpperInvariant();
            var ledger = rows.Where(t => string.Equals(t.Ticker?.Trim(), symbol, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var doubt in doubts)
                if (doubt.Pay <= end && PortfolioProfitabilityEngine.ComputeQuantityUpToDate(ledger, doubt.Record) > 1e-8)
                    waiting.Add((doubt.Pay.ToString("yyyy-MM", inv), symbol));
        }
        // The bank's own balance on the last business day of the month, or after it.
        bool Stated(string key, DateOnly close)
        {
            for (var day = close; ; day = day.AddDays(-1))
            {
                if (marks?.ContainsKey((key, day)) == true) return true;
                if (FixedIncomeYieldEngine.IsBusinessDay(day)) return false;
            }
        }
        var wealth = new List<WealthDay>();
        decimal index = 1;
        var months = new List<DailyTwrMonth>();
        var first = trades.Min(g => g.Key);
        DateOnly? quoteDate = null;
        var fxDate = market.DailyPtaxSales?.Where(p => p.Key <= end && double.IsFinite(p.Value) && p.Value > 0)
            .Max(p => (DateOnly?)p.Key);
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
            var estimates = new Dictionary<string, int>();
            var evidence = new Dictionary<string, int>();
            var held = new HashSet<string>();
            // Fixed income valued by a curve in the month, with the code that says so.
            var accruing = new Dictionary<string, string>();
            var carried = positions.Where(p => p.Value.Value > 0 || p.Value.Units > 0).Select(p => p.Key).ToHashSet();
            if (reference != null && start <= reference.Through && through >= reference.From)
            {
                // Two sources that agree confirm each other. Only what differs may still change the month.
                var check = comparisons?.GetValueOrDefault(start.ToString("yyyy-MM", inv));
                var differences = check == null ? 0 : check.ReferenceOnly + check.BookOnly + check.DifferentAmount;
                (differences > 0 ? estimates : evidence)["investidor10_payments"] = Math.Max(1, differences);
            }
            var blockers = new Dictionary<string, int>();
            var missingDates = new SortedSet<DateOnly>();
            void Flag(string key) => estimates[key] = estimates.GetValueOrDefault(key) + 1;
            void Document(string key) => evidence[key] = evidence.GetValueOrDefault(key) + 1;
            void Block(string key)
            {
                blockers[key] = blockers.GetValueOrDefault(key) + 1;
                invalid = true;
            }
            if (invalid) Block("invalid_opening");
            var opening = previous;
            var exposed = false;
            decimal factor = 1, flow = 0, weighted = 0, receipts = 0;
            var days = new List<WealthDay>();
            for (var day = start < first ? first : start; day <= through; day = day.AddDays(1))
            {
                var iso = day.ToString("yyyy-MM-dd", inv);
                // The close and the CDI of the current day are still to come. Their absence is not a gap yet.
                var past = day < end;
                if (conflicts.Contains(iso)) Block("income_conflict");
                decimal buys = 0, sales = 0, conversions = 0;
                // Plan flows settle at the day's closing quote: they do not share in the day's return.
                decimal closingBuys = 0, closingSales = 0;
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
                    held.Add(key);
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
                    // Interest the contract pays leaves the accrued balance. The payment itself is counted as income.
                    if (t.Type is "Rendimento" or FixedIncomeYieldEngine.Amortization && h.Curve != null && h.Rate == 0 &&
                        FixedIncomeYieldEngine.Contract(market.Products, rows[0].OwnerId, t.CustomProductId ?? h.Product, key)
                            is { } paper)
                    {
                        var payment = Math.Abs((decimal)t.TotalBrl);
                        if (t.Type == "Rendimento" && FixedIncomeYieldEngine.PaysInterest(paper)) { h.Sell += payment; continue; }
                        // Principal paid back is money leaving, like a redemption.
                        if (t.Type != "Rendimento" && FixedIncomeYieldEngine.Amortizes(paper))
                        { h.Sell += payment; sales += payment; continue; }
                    }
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
                    }
                    else if (t.Currency is not ("BRL" or "USD")) { Block("unsupported_currency"); continue; }
                    var fee = Math.Abs((decimal)t.FeesBrl);
                    var plan = plans.Contains(key);
                    var awaitingQuote = plan && PlanQuotes.Pending(t);
                    var closing = plan && (awaitingQuote || quotes!.ContainsKey((key, day)));
                    if (conversion) conversions += buy ? amount : -amount;
                    else if (closing && buy) closingBuys += amount + fee;
                    else if (closing) closingSales += amount - fee;
                    else if (buy) buys += amount + fee;
                    else sales += amount - fee;
                    if (awaitingQuote) { h.Cash += amount; continue; }
                    if (ManagementScope.Deferred(key))
                    {
                        if (t.YieldCurve is not { CurveType: "pct_cdi", RateValue: > 0 } curve ||
                            h.Rate != 0 && h.Rate != (decimal)curve.RateValue)
                        { Block("rdb_curve"); continue; }
                        h.Rate = (decimal)curve.RateValue;
                        if (buy) h.Buy += amount; else h.Sell += amount;
                        continue;
                    }
                    // Any fixed income with contract terms accrues on them and needs no units.
                    // A position already held in units stays in units.
                    if (h.Curve != null || h.Units == 0 && !conversion && !priced.Contains(key) &&
                        PortfolioConstants.NormalizeAssetClass(t.AssetClass) == "Renda Fixa")
                    {
                        var stated = t.YieldCurve is { } own && AssetPricing.Valid(own) ? own : Agreed(t.CustomProductId, key);
                        if ((stated ?? h.Curve) is { } terms)
                        {
                            if (h.Curve != null && stated != null && (h.Value > 0 || h.Buy > 0) &&
                                (stated.CurveType, stated.RateValue) != (h.Curve.CurveType, h.Curve.RateValue))
                            { Block("curve_conflict"); continue; }
                            h.Curve = terms;
                            h.Product ??= t.CustomProductId;
                            if (buy) h.Buy += amount; else h.Sell += amount;
                            continue;
                        }
                    }
                    if (q == 0) { Block("missing_units"); continue; }
                    if (buy)
                    {
                        h.Value += conversion ? transferred ?? 0 : amount;
                        h.Units += q;
                        if (conversion && !plans.Contains(key) && !prices.ContainsKey((key, day))) Flag("conversion_mark");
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
                        if (h.Units == 0) (h.LastPrice, h.Stale) = (null, 0);
                    }
                }
                if (Math.Abs(conversions) > 0.01m) Block("unpaired_conversion");
                // The first price of a position held at cost restates its opening. What it gained or lost
                // before that has no day: it goes to the balance as an entry, never to the return of this one.
                decimal restated = 0;
                bool rough = false, adjusted = false;
                if (market.UnreleasedPrices is { } unreleased)
                    foreach (var (key, h) in positions)
                        if (h.CostUnits > 0 && unreleased.Contains(key) &&
                            prices.TryGetValue((key, day), out var opened) && opened > 0)
                        {
                            restated += h.CostUnits * opened - h.Cost;
                            h.CostUnits = 0;
                            adjusted = true;
                            Flag("price_basis");
                        }
                decimal close = 0;
                foreach (var (key, h) in positions)
                {
                    if (h.Units > 0) held.Add(key);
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
                                if (past) { missingDates.Add(day); Flag("missing_cdi"); }
                                // Only bridge a short publication delay in the management series.
                                if (!snapshot && cdiDate is { } published &&
                                    day.DayNumber - published.DayNumber is > 0 and <= 7)
                                {
                                    if (bankSymbols.Contains(key))
                                    {
                                        rate = (Math.Pow(1 + market.CdiAnnualPct * (double)h.Rate / 10000, 1d / 252) - 1) * 10000 / (double)h.Rate;
                                        if (past) Flag("estimated_cdi");
                                    }
                                    else { rate = market.HistoricalDailyCdiPct![published]; if (past) Flag("carried_cdi"); }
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
                            adjusted = true;
                            Document("bank_statement");
                        }
                        h.Buy = h.Sell = 0;
                        accruing[key] = "rdb_gross_cdi";
                    }
                    else if (h.Curve is { } terms)
                    {
                        if (h.Value == 0 && h.Buy == 0 && h.Sell == 0) continue;
                        // The curve engine accrues on the days the CDI was published, and on
                        // business days after the last publication. Keep the same calendar.
                        double cdi = 0;
                        var published = market.HistoricalDailyCdiPct?.TryGetValue(day, out cdi) == true && double.IsFinite(cdi);
                        var accrues = published || (cdiDate == null || day > cdiDate) && FixedIncomeYieldEngine.IsBusinessDay(day);
                        var growth = 1d;
                        if (accrues && h.Value > 0)
                        {
                            var follows = terms.CurveType is "pct_cdi" or "cdi_plus";
                            if (follows && !published)
                            {
                                cdi = 0;
                                if (past) { missingDates.Add(day); Flag("missing_cdi"); }
                                if (cdiDate is { } latest && day.DayNumber - latest.DayNumber is > 0 and <= 7)
                                { cdi = market.HistoricalDailyCdiPct![latest]; if (past) Flag("carried_cdi"); }
                            }
                            var spread = Math.Pow(1 + terms.RateValue / 100, 1d / 252);
                            if (terms.CurveType == "pct_cdi") growth = 1 + cdi / 100 * terms.RateValue / 100;
                            else if (terms.CurveType == "cdi_plus") growth = (1 + cdi / 100) * spread;
                            else if (terms.CurveType == "prefixado") growth = spread;
                            else if (market.HistoricalMonthlyIpcaPct?.TryGetValue((day.Year, day.Month), out var inflation) == true &&
                                double.IsFinite(inflation) && inflation > -100) growth = Math.Pow(1 + inflation / 100, 1d / 21) * spread;
                            else
                            {
                                growth = Math.Pow(1 + Math.Max(0, market.IpcaAnnualPct) / 100, 1d / 252) * spread;
                                Flag("estimated_ipca");
                            }
                        }
                        var accrued = h.Value * (decimal)growth + h.Buy - h.Sell;
                        if (accrued < 0) Flag("curve_excess_redemption");
                        h.Value = Math.Max(0, accrued);
                        h.Buy = h.Sell = 0;
                        accruing[key] = "contract_curve";
                        // The bank's own balance, from whatever bank, replaces the curve on its day.
                        if (marks?.TryGetValue((key, day), out var stated) == true)
                        {
                            h.Value = (decimal)stated.Gross;
                            adjusted = true;
                            Document("bank_statement");
                        }
                    }
                    else if (h.Units <= 0 && h.Cash == 0)
                    {
                        h.CostUnits = 0;
                        continue;
                    }
                    else if (plans.Contains(key))
                    {
                        if (quotes!.TryGetValue((key, day), out var quote) && quote > 0)
                        {
                            h.Value = h.Units * quote;
                            h.LastPrice = day;
                        }
                    }
                    else if (prices.TryGetValue((key, day), out var price) && price > 0)
                    {
                        h.Value = h.Units * price;
                        h.LastPrice = day;
                        h.Stale = 0;
                        quoteDate = day;
                    }
                    else
                    {
                        var session = Session(key, day);
                        if (h.LastPrice == null) (h.CostUnits, h.Cost) = (h.Units, h.Value);
                        else if (session) h.Stale++;
                        // A week is five sessions.
                        var old = h.LastPrice != null && h.Stale > 5;
                        rough |= h.LastPrice == null || session || old;
                        if (session && past)
                        {
                            Flag(h.LastPrice == null ? "ledger_cost" : "carried_price");
                            if (old) Flag("price_older_than_week");
                        }
                    }
                    // Reconcile the end snapshot separately. A change of price
                    // basis is neither a cash flow nor a one-day investment gain.
                    if (day == end && closingPositions?.TryGetValue(key, out var position) == true &&
                       position.OwnerId == rows[0].OwnerId && position.Pricing?.ValueBrl is > 0 &&
                       string.CompareOrdinal(position.Pricing.AsOf.Split('T')[0], iso) <= 0 &&
                       position.BalanceBrl > 0 && double.IsFinite(position.BalanceBrl))
                    {
                        var actual = (decimal)position.BalanceBrl;
                        if (actual != h.Value + h.Cash) adjustments[key] = actual - h.Value - h.Cash;
                    }
                    close += h.Value + h.Cash;
                }
                var cash = paid[iso].Sum(e => (decimal)e.NetTotalBrl);
                var entries = buys + restated;
                var basis = previous + entries;
                var nav = close - closingBuys + closingSales + sales + cash;
                if (basis > 0)
                {
                    exposed = true;
                    if (nav < 0) Block("negative_nav");
                    else factor *= nav / basis;
                }
                // A first contribution at the close opens the position with a zero return.
                // Units are rounded to four places, so allow the resulting cent.
                else if (closingBuys > 0 && Math.Abs(nav) <= 0.01m) exposed = true;
                else if (nav != 0) Block("missing_basis");
                var balance = day == end && adjustments.Count > 0 ? decimal.Round(close + adjustments.Values.Sum(), 2) : close;
                adjusted |= day == end && adjustments.Count > 0;
                var moved = buys != 0 || sales != 0 || closingBuys != 0 || closingSales != 0;
                // A day without a session enters only with a flow, an adjustment, or as the close of
                // its month when the balance is not the one of the last day already in the series.
                if ((basis > 0 || balance != 0 || moved) && (FixedIncomeYieldEngine.IsBusinessDay(day) || moved || adjusted ||
                    day == through && (days.Count == 0 || days[^1].BalanceBrl != balance)))
                    days.Add(new(day, balance, buys - sales + closingBuys - closingSales, rough, adjusted) { ReturnIndex = factor });
                previous = close;
                receipts += cash;
                flow += entries - sales + closingBuys - closingSales;
                weighted += (entries * (through.Day - day.Day + 1) - sales * (through.Day - day.Day)
                    + (closingBuys - closingSales) * (through.Day - day.Day)) / through.Day;
            }
            // Between two proven closes the return of the month is exact, whatever was carried inside it.
            // What opened in the month needs only its close, and what left in it only its opening.
            bool Between(string key, bool open, Func<string, DateOnly, bool> proven) =>
                (!carried.Contains(key) || proven(key, start.AddDays(-1))) && (!open || through == last && proven(key, last));
            foreach (var (key, code) in accruing)
                if (!Between(key, positions[key].Value > 0, Stated)) Flag(code);
            var quoted = plans.Where(k => positions.TryGetValue(k, out var h) && (carried.Contains(k) || h.Units > 0 || h.Cash > 0)).ToArray();
            if (quoted.Length > 0)
                (quoted.All(k => Between(k, positions[k].Units > 0 || positions[k].Cash > 0, (key, day) => PlanQuotes.On(market, key, day) != null))
                    ? evidence : estimates)["monthly_quote"] = 1;
            // One for each ticker with income still to be known in the month.
            var name = start.ToString("yyyy-MM", inv);
            var unknown = waiting.Where(r => r.Month == name).Select(r => r.Symbol).Union(held.Where(uncollected.Contains)).Count();
            if (unknown > 0) estimates["known_payments_only"] = unknown;
            if (!exposed) blockers["no_exposure"] = 1;
            if (invalid || !exposed) linked = null;
            linked *= factor;
            // The index restarts after a blocked month, whose days have no balance to publish.
            if (blockers.Count > 0) index = 1;
            else
            {
                wealth.AddRange(days.Select(d => d with { ReturnIndex = index * d.ReturnIndex }));
                index *= factor;
            }
            decimal? dietz = invalid || opening + weighted <= 0 ? null : (previous - opening - flow + receipts) * 100 / (opening + weighted);
            dietzLinked *= 1 + dietz / 100;
            months.Add(new(name, invalid || !exposed ? null : (factor - 1) * 100, (linked - 1) * 100,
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
                Evidence = evidence,
                PaymentComparison = comparisons?.GetValueOrDefault(name)
            });
        }
        return new(source, months)
        {
            Days = wealth,
            LastQuoteDate = quoteDate,
            LastPtaxDate = fxDate,
            ClosingAdjustmentsBrl = adjustments.Count > 0 ? adjustments : null,
            LastCdiDate = cdiDate,
            ReferencePaymentsThrough = reference?.Through
        };
    }
}
