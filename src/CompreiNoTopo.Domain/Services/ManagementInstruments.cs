using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

/// Management-only cumulative return per held instrument. It reuses the balance and income
/// resolvers of the portfolio scope and never feeds the observed series or fiscal figures.
/// A purchase or sale as a valuation of the position: units held before and after, and the
/// trade's value per unit in reais. Unit is null when the trade carries no price.
public sealed record TradeAnchor(string Date, decimal Before, decimal After, decimal? Unit);

internal static class ManagementInstruments
{
    internal static (List<ManagementInstrument> Held, Dictionary<string, List<ManagementRow>> Months) Build(List<ReturnSeries> series,
        IReadOnlyList<PortfolioTransaction> rows, Dictionary<string, PortfolioAsset> positions,
        ConsolidationMarketContext? context, DividendsConsolidatedSummary income, DateOnly end,
        IReadOnlyDictionary<string, List<TradeAnchor>>? anchors = null)
    {
        var through = end.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var payments = new ManagementIncome(income, context, end);
        // Closed positions are resolved too: the class they belonged to needs their months.
        var months = series.ToDictionary(s => s.Key, s => Resolve(s, rows,
            positions.Values.FirstOrDefault(p => p.Ticker.Trim().Equals(s.Key, StringComparison.OrdinalIgnoreCase)),
            context, payments, through, end, anchors?.GetValueOrDefault(s.Key)), StringComparer.OrdinalIgnoreCase);
        var observed = series.ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);
        var result = new List<ManagementInstrument>();
        foreach (var position in positions.Values.Where(p => p.Quantity > 0 || p.BalanceBrl > 0)
                     .OrderBy(p => p.Ticker.Trim().ToUpperInvariant(), StringComparer.Ordinal))
        {
            var key = position.Ticker.Trim().ToUpperInvariant();
            // An orphan position must stay visible with its reason.
            result.Add(months.TryGetValue(key, out var resolved)
                ? (Inherited(key, months, anchors) is { } before ? Link(key, [.. before, .. resolved], true) : Link(key, resolved)) with
                { EstimatedMonths = Estimated(observed[key], resolved) }
                : new(key, null, "unavailable", null, 0, new(), "unsupported_book", null));
        }
        return (result, months);
    }

    /// The months of the codes this one replaced, oldest first. A code change is a cataloged pair
    /// whose two legs are in the ledger on the same day: the sale that empties the old code and
    /// the first purchase of the new one.
    private static List<ManagementRow>? Inherited(string key, Dictionary<string, List<ManagementRow>> months,
        IReadOnlyDictionary<string, List<TradeAnchor>>? anchors, int depth = 0)
    {
        if (anchors == null || depth > 4 || TickerSuccessions.Before(key) is not { } old ||
            !anchors.TryGetValue(key, out var entry) || !anchors.TryGetValue(old, out var exit) ||
            entry[0] is not { Before: 0, After: > 0 } first || exit[^1] is not { After: <= 0.0000001m } last ||
            first.Date != last.Date || !months.TryGetValue(old, out var rows) ||
            rows.Any(r => !r.Idle && r.Blocker != null)) return null;
        return Inherited(old, months, anchors, depth + 1) is { } earlier ? [.. earlier, .. rows] : rows;
    }

    /// The rate of each month whose only gap is the coverage of the income. A month that opens or closes at cost, or at
    /// the close of an earlier month, is left out: its rate is not the change of that month.
    private static List<ManagementInstrumentMonth> Estimated(ReturnSeries observed, List<ManagementRow> rows)
    {
        var gaps = observed.Points.ToDictionary(p => p.Input.Month, p => p.Gap);
        var result = new List<ManagementInstrumentMonth>();
        var carried = false;
        foreach (var row in rows)
        {
            var opening = carried;
            carried = row.Labels.Any(l => l is "split_cost" or "ledger_cost" or "conversion_cost" or "prior_close");
            if (row.Idle || row.Blocker != null || opening || carried || gaps.GetValueOrDefault(row.Month) != "income_coverage") continue;
            result.Add(new(row.Month, row.RatePct, "estimated", "income_coverage",
                [.. row.Labels.OfType<string>().Where(l => !ManagementScope.Documented(l))]));
        }
        return result;
    }

    private static ManagementInstrument Link(string key, List<ManagementRow> rows, bool inherited = false)
    {
        var estimates = new Dictionary<string, int>();
        var evidence = new Dictionary<string, int>();
        void Count(string? reason)
        {
            if (reason == null) return;
            var counts = ManagementScope.Documented(reason) ? evidence : estimates;
            counts[reason] = counts.GetValueOrDefault(reason) + 1;
        }

        decimal? linked = null;
        string? from = null;
        var months = 0;
        string? counted = null;
        foreach (var row in rows)
        {
            if (row.Idle)
            {
                foreach (var label in row.Labels) Count(label);
                continue;
            }
            if (row.Blocker != null)
                return new(key, null, "unavailable", from, months, estimates, row.Blocker, row.Month) { Evidence = evidence };
            linked = ((1 + (linked ?? 0) / 100m) * (1 + row.RatePct / 100m) - 1) * 100m;
            // The month of a code change has one row under each code.
            if (row.Month != counted) months++;
            counted = row.Month;
            from ??= row.Month;
            foreach (var label in row.Labels) Count(label);
        }
        if (linked != null && inherited) Count("predecessor");
        return linked == null
            ? new(key, null, "unavailable", null, 0, estimates, "no_exposure", null) { Evidence = evidence }
            : new(key, linked, estimates.Count == 0 ? "verified" : "estimated", from, months, estimates, null, null) { Evidence = evidence };
    }

    private static List<ManagementRow> Resolve(ReturnSeries instrument, IReadOnlyList<PortfolioTransaction> rows,
        PortfolioAsset? position, ConsolidationMarketContext? context, ManagementIncome payments, string through,
        DateOnly end, List<TradeAnchor>? anchors = null)
    {
        var key = instrument.Key;
        var quota = DailyCurve(instrument, rows, position, context, end);
        var previousQuota = 1.0;
        var closes = ManagementBalances.Resolve(instrument, rows, context, position);
        // Market closes of a ticker with a quantity event have an opaque basis in every month,
        // including those before the event.
        var hasSplit = instrument.Points.Any(p => p.Input.Gap == "split_basis");
        var marked = position is { BalanceBrl: > 0 } && position.Pricing is not { ValueBrl: null };
        var result = new List<ManagementRow>();
        decimal? previousBalance = 0;
        string? previousMonth = null;
        // The last known value of the position: after a trade, or at a month end with a market balance.
        decimal? held = null;
        var trades = (anchors ?? []).ToLookup(a => a.Date[..7]);
        for (var i = 0; i < instrument.Points.Count; i++)
        {
            var input = instrument.Points[i].Input;
            var month = input.Month;
            var close = closes[month];
            var balance = close.Balance;
            var mark = close.Estimate;
            if (hasSplit && input.Source is "close" or "close_fx" or "supplemental_close_fx" &&
                mark != "documented_close" && input.Capital is > 0)
            {
                balance = input.Capital;
                mark = "split_cost";
            }
            // Anchor the cumulative rate on the current valuation when the last close is a cost mark.
            if (i == instrument.Points.Count - 1 && month == through && marked &&
                (balance == null || mark is "split_cost" or "ledger_cost" or "conversion_cost" or "prior_close"))
            {
                balance = (decimal)position!.BalanceBrl;
                mark = "position_mark";
            }
            var (amount, reason) = payments.Resolve(key, input);
            var start = previousMonth != null && Next(previousMonth) == month ? previousBalance : 0;
            var openingQuota = previousQuota;
            var closingQuota = quota?.Invoke(month);
            previousQuota = closingQuota ?? previousQuota;
            previousBalance = balance;
            previousMonth = month;

            // Each trade values the position at its own price, so a contribution never dilutes the
            // change that came before it. A month end marked at cost is not a valuation.
            decimal factor = 1, peak = start ?? 0;
            var chained = quota == null && anchors != null && trades[month].All(a => a.Unit != null);
            if (start > 0) held ??= start;
            foreach (var trade in trades[month])
            {
                if (trade.Unit is not { } price) { held = null; continue; }
                if (trade.Before > 0 && held > 0) factor *= trade.Before * price / held.Value;
                held = trade.After > 0 ? trade.After * price : 0;
                peak = Math.Max(peak, Math.Max(trade.Before, trade.After) * price);
            }
            if (balance != null && mark is not ("split_cost" or "ledger_cost" or "conversion_cost"))
            {
                if (balance > 0 && held > 0) factor *= balance.Value / held.Value;
                held = balance;
            }

            // No exposure. A reopened position keeps its chain instead of restarting it.
            if (start == 0 && balance == 0 && input.Flow == 0)
            {
                result.Add(new(month, 0, 0, 0, 0, amount, 0, false, amount is not (null or 0m) ? ["no_exposure"] : [], null, true));
                continue;
            }

            string? blocker = start == null ? "missing_opening"
                : balance is null or < 0 ? input.Gap ?? "missing_close"
                : amount == null ? reason ?? "income_coverage"
                : input.Flow == null || input.WeightedFlow == null ? "missing_flow" : null;
            decimal rate = 0;
            if (blocker == null && closingQuota is { } unit)
            {
                // The contract accrues by the day. A monthly rate on balances would count the
                // days the money was out as if it had earned nothing on a full base.
                rate = (decimal)(unit / openingQuota - 1) * 100m;
                mark = "daily_curve";
            }
            else if (blocker == null)
            {
                // Opening month: rate on the amount invested. Closing month: rate on the opening
                // balance. Day weighting shrinks the base when the trade is near a month boundary
                // and would amplify the rate of an instrument that was held for part of the month.
                // A position opened and closed inside the month has no closing balance: its net flow
                // is the result, not the amount invested, and stays on the day-weighted base.
                var basis = start == 0 && input.Flow > 0 && balance > 0 ? input.Flow!.Value
                    : balance == 0 && start > 0 && input.Flow < 0 ? start!.Value
                    : start!.Value + input.WeightedFlow!.Value;
                if (chained && basis <= 0) basis = peak;
                if (basis <= 0) blocker = "nonpositive_base";
                else
                {
                    rate = chained ? (factor - 1) * 100m + amount!.Value * 100m / basis
                        : (balance!.Value - start.Value - input.Flow!.Value + amount!.Value) * 100m / basis;
                    if (rate <= -100m) blocker = "invalid_rate";
                }
            }
            result.Add(new(month, start, balance, input.Flow, input.WeightedFlow, amount, rate,
                blocker == null && closingQuota != null,
                new[] { mark, reason, input.Estimate }.Where(x => x != null).Distinct().ToArray(), blocker));
        }
        return result;
    }

    /// The unit value at each month end, for an instrument valued by one valid contract curve
    /// in every month. Null leaves the monthly balance method in place.
    private static Func<string, double?>? DailyCurve(ReturnSeries instrument, IReadOnlyList<PortfolioTransaction> rows,
        PortfolioAsset? position, ConsolidationMarketContext? context, DateOnly end)
    {
        if (instrument.Points.Count == 0 || !instrument.Points.Any(p => p.Input.Source == "contract_curve") ||
            instrument.Points.Any(p => p.Input.Source is not ("contract_curve" or "curve" or "closed") || p.Input.Gap != null))
            return null;
        var through = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var trades = rows.Where(t => string.Equals(t.Ticker?.Trim(), instrument.Key, StringComparison.OrdinalIgnoreCase) &&
                t.Status is not ("Cancelado" or "Cancelada" or "A Receber") && string.CompareOrdinal(t.Date, through) <= 0)
            .DistinctBy(t => t.Id).OrderBy(t => t.Date, StringComparer.Ordinal)
            .ThenBy(t => t.Type is "Compra" or "Aporte" ? 0 : t.Type is "Venda" or "Retirada" ? 2 : 1)
            .ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
        var curves = trades.Select(t => t.YieldCurve).Where(c => c != null).Distinct().ToArray();
        if (curves.Length == 0 && position?.YieldCurve != null) curves = [position.YieldCurve];
        if (curves.Length != 1 || curves[0] is not { } terms || !AssetPricing.Valid(terms) || terms.CurveType == "ipca_plus")
            return null;
        return month =>
        {
            var first = DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var last = first.AddMonths(1).AddDays(-1);
            if (last > end) last = end;
            var value = FixedIncomeYieldEngine.ComputeDetailedAccrual(trades, terms, last,
                historicalDailyCdiPct: terms.CurveType == "prefixado" ? null : context?.HistoricalDailyCdiPct,
                bankMarks: context?.BankMarks).TwrQuota;
            return double.IsFinite(value) && value > 0 ? value : null;
        };
    }

    private static string Next(string month) =>
        DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture).AddMonths(1)
            .ToString("yyyy-MM", CultureInfo.InvariantCulture);
}
