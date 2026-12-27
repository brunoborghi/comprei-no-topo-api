using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

/// Management-only cumulative return per held instrument. It reuses the balance and income
/// resolvers of the portfolio scope and never feeds the observed series or fiscal figures.
internal static class ManagementInstruments
{
    internal static List<ManagementInstrument> Build(List<ReturnSeries> series,
        IReadOnlyList<PortfolioTransaction> rows, Dictionary<string, PortfolioAsset> positions,
        ConsolidationMarketContext? context, DividendsConsolidatedSummary income, DateOnly end)
    {
        var through = end.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var payments = new ManagementIncome(income, context, end);
        var byKey = series.ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);
        var result = new List<ManagementInstrument>();
        foreach (var position in positions.Values.Where(p => p.Quantity > 0 || p.BalanceBrl > 0)
                     .OrderBy(p => p.Ticker.Trim().ToUpperInvariant(), StringComparer.Ordinal))
        {
            var key = position.Ticker.Trim().ToUpperInvariant();
            // An orphan position must stay visible with its reason.
            result.Add(byKey.TryGetValue(key, out var instrument)
                ? Link(instrument, rows, position, context, payments, through)
                : new(key, null, "unavailable", null, 0, new(), "unsupported_book", null));
        }
        return result;
    }

    private static ManagementInstrument Link(ReturnSeries instrument, IReadOnlyList<PortfolioTransaction> rows,
        PortfolioAsset position, ConsolidationMarketContext? context, ManagementIncome payments, string through)
    {
        var key = instrument.Key;
        var closes = ManagementBalances.Resolve(instrument, rows, context, position);
        // Market closes of a ticker with a quantity event have an opaque basis in every month,
        // including those before the event.
        var hasSplit = instrument.Points.Any(p => p.Input.Gap == "split_basis");
        var marked = position.BalanceBrl > 0 && position.Pricing is not { ValueBrl: null };
        var estimates = new Dictionary<string, int>();
        void Count(string? reason)
        {
            if (reason != null) estimates[reason] = estimates.GetValueOrDefault(reason) + 1;
        }

        decimal? linked = null;
        decimal previousBalance = 0;
        string? previousMonth = null, from = null;
        var months = 0;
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
                balance = (decimal)position.BalanceBrl;
                mark = "position_mark";
            }
            var (amount, reason) = payments.Resolve(key, input);
            var start = previousMonth != null && Next(previousMonth) == month ? previousBalance : 0;

            // No exposure. A reopened position keeps its chain instead of restarting it.
            if (start == 0 && balance == 0 && input.Flow == 0)
            {
                if (amount is not (null or 0m)) Count("no_exposure");
                previousBalance = 0;
                previousMonth = month;
                continue;
            }

            string? blocker = balance is null or < 0 ? input.Gap ?? "missing_close"
                : amount == null ? reason ?? "income_coverage"
                : input.Flow == null || input.WeightedFlow == null ? "missing_flow" : null;
            decimal rate = 0;
            if (blocker == null)
            {
                // Opening month: rate on the amount invested. Closing month: rate on the opening
                // balance. Day weighting shrinks the base when the trade is near a month boundary
                // and would amplify the rate of an instrument that was held for part of the month.
                var basis = start == 0 && input.Flow > 0 ? input.Flow!.Value
                    : balance == 0 && start > 0 && input.Flow < 0 ? start
                    : start + input.WeightedFlow!.Value;
                if (basis <= 0) blocker = "nonpositive_base";
                else
                {
                    rate = (balance!.Value - start - input.Flow!.Value + amount!.Value) * 100m / basis;
                    if (rate <= -100m) blocker = "invalid_rate";
                }
            }
            if (blocker != null)
                return new(key, null, "unavailable", from, months, estimates, blocker, month);

            linked = ((1 + (linked ?? 0) / 100m) * (1 + rate / 100m) - 1) * 100m;
            months++;
            from ??= month;
            foreach (var label in new[] { mark, reason, input.Estimate }.Where(x => x != null).Distinct())
                Count(label);
            previousBalance = balance!.Value;
            previousMonth = month;
        }
        return linked == null
            ? new(key, null, "unavailable", null, 0, estimates, "no_exposure", null)
            : new(key, linked, estimates.Count == 0 ? "verified" : "estimated", from, months, estimates, null, null);
    }

    private static string Next(string month) =>
        DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture).AddMonths(1)
            .ToString("yyyy-MM", CultureInfo.InvariantCulture);
}
