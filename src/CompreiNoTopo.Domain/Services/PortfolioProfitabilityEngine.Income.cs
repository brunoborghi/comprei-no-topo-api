using System.Globalization;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

public static partial class PortfolioProfitabilityEngine
{
    /// <summary>
    /// Builds a single pre-computed, BFF-authoritative dividends summary across ALL historical
    /// transactions (active and closed positions), net of 15% JCP withholding and converted to BRL
    /// using historical BCB PTAX FX for USD assets. Persisted in Firestore consolidated/summary for O(1) reads.
    /// </summary>
    public static DividendsConsolidatedSummary BuildDividendsConsolidatedSummary(
        IReadOnlyList<PortfolioTransaction> allTransactions,
        IReadOnlyList<PortfolioAsset> consolidatedAssets,
        DateOnly asOfDate,
        ConsolidationMarketContext? marketContext, int limit = 500)
    {
        var activeByTicker = consolidatedAssets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var entries = new List<ConsolidatedDividendEntry>();
        var rights = new List<IncomeRight>();
        var gaps = new SortedDictionary<string, (string AssetClass, SortedSet<string> Reasons)>(StringComparer.Ordinal);
        static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var group in allTransactions.Where(t => !string.IsNullOrWhiteSpace(t.Ticker))
                     .GroupBy(t => t.Ticker!.Trim().ToUpperInvariant()))
        {
            var ticker = group.Key;
            var txs = group.OrderBy(t => t.Date, StringComparer.Ordinal).ToList();
            var assetClass = activeByTicker.GetValueOrDefault(ticker)?.AssetClass ?? PortfolioConstants.NormalizeAssetClass(txs[0].AssetClass);
            void Miss(string reason)
            {
                if (!gaps.TryGetValue(ticker, out var gap)) gaps[ticker] = gap = (assetClass, new(StringComparer.Ordinal));
                gap.Reasons.Add(reason);
            }
            var manual = new List<(PortfolioTransaction Tx, ConsolidatedDividendEntry Entry)>();
            foreach (var tx in txs.Where(t => t.Type is "Dividendo" or "Rendimento" or "JCP").DistinctBy(t => t.Id))
            {
                if (tx.Status is "Cancelado" or "Cancelada") continue;
                if (!DateOnly.TryParseExact(tx.Date, "yyyy-MM-dd", out var date) || tx.TotalBrl < 0) { Miss("invalid_receipt"); continue; }
                var row = new ConsolidatedDividendEntry(tx.Id, tx.Date, tx.Date, ticker, assetClass, tx.Type,
                    tx.Quantity ?? 0, tx.UnitPrice ?? 0, tx.Currency, tx.Currency == "BRL" ? 1 : 0, Math.Round(tx.TotalBrl, 2),
                    "manual", string.IsNullOrWhiteSpace(tx.Notes) ? tx.Type : tx.Notes,
                    date > asOfDate || tx.Status == "A Receber" ? "A Receber" : "Pago");
                manual.Add((tx, row));
                entries.Add(row);
            }
            List<HistoricalDividendEvent>? events = null;
            marketContext?.CorporateDividendsByTicker?.TryGetValue(ticker, out events);
            var ordered = txs.Where(t => t.Status is not ("Cancelado" or "Cancelada" or "A Receber")).ToList();
            if (assetClass is "Ações BR" or "FIIs" or "Stocks EUA" or "BDRs" or "ETFs" or PortfolioConstants.ListedFunds)
            {
                // An asset nobody ever held at the end of a day had no right to anything. A receipt shows that it was held.
                if (SourceGap(ticker, events != null, marketContext) is { } reason && (manual.Count > 0 || ordered.Any(t =>
                    DateOnly.TryParseExact(t.Date, "yyyy-MM-dd", out var day) && ComputeQuantityUpToDate(ordered, day) > 1e-8))) Miss(reason);
                if (marketContext?.IncomeDoubts?.GetValueOrDefault(ticker)?.Any(d => d.Record <= asOfDate &&
                    ComputeQuantityUpToDate(ordered, d.Record) > 1e-8) == true) Miss("unconfirmed_distribution");
            }
            if (events is null || marketContext is null) continue;
            var used = new HashSet<string>();
            var held = new List<(HistoricalDividendEvent Event, double Quantity, string Kind, string Id, CorporateEventOverride[] Overrides,
                DateOnly? Pay, double Unit, double Gross)>();
            var payments = CorporateDividendCanonicalizer.WithoutSettled(
                CorporateDividendCanonicalizer.Canonicalize(events, assetClass, ticker));
            // A previous identifier that several installments had works as theirs does: without a number, it is the first.
            var shared = payments.SelectMany(e => e.Aliases ?? Enumerable.Empty<string>()).GroupBy(a => a, StringComparer.Ordinal)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            bool Names(string? saved, HistoricalDividendEvent ev, string id) => !string.IsNullOrEmpty(saved) &&
                (saved == $"{id}#{ev.Installment}" || ev.Installment == "1" && saved == id || ev.Aliases?.Any(alias =>
                    shared.Contains(alias) ? saved == $"{alias}#{ev.Installment}" || ev.Installment == "1" && saved == alias
                        : saved == alias || saved == $"{alias}#1" || saved == $"{alias}#{ev.Installment}") == true);
            foreach (var ev in payments)
            {
                var record = ev.RecordDate ?? ev.ExDate;
                if (record > asOfDate || ev.AmountPerShare <= 0) continue;
                var qty = ComputeQuantityUpToDate(ordered, record);
                // Without the record date the right is only in doubt when the quantity changed around the ex date.
                if (ev.RecordDate == null && (Math.Abs(ComputeQuantityUpToDate(ordered, record.AddDays(-5)) - qty) > 1e-8 ||
                    Math.Abs(ComputeQuantityUpToDate(ordered, record.AddDays(5)) - qty) > 1e-8)) Miss("missing_record_date");
                if (qty <= 1e-8) continue;
                var kind = ev.IsJcp ? "JCP" : assetClass == "FIIs" ? "Rendimento" : "Dividendo";
                var id = string.IsNullOrWhiteSpace(ev.EventId)
                    ? FormattableString.Invariant($"{ticker}|{kind}|{ev.ExDate:yyyyMMdd}|{ev.PaymentDate:yyyyMMdd}|{ev.AmountPerShare:R}|{ev.Currency}")
                    : ev.EventId;
                var overrides = (marketContext.IncomeOverrides ?? []).Where(o => o.OwnerId == txs[0].OwnerId &&
                    o.Ticker.Equals(ticker, StringComparison.OrdinalIgnoreCase) && Names(o.EventKey, ev, id)).ToArray();
                var ov = overrides.Length == 1 ? overrides[0] : null;
                var pay = ev.PaymentDate;
                if (ev.Source.Equals("cvm", StringComparison.OrdinalIgnoreCase)) pay = null;
                if (DateOnly.TryParseExact(ov?.PaymentDate, "yyyy-MM-dd", out var overrideDay)) pay = overrideDay;
                var unit = ov?.AmountPerShare ?? ev.AmountPerShare;
                held.Add((ev, qty, kind, id, overrides, pay, unit, Math.Round(qty * unit, 8)));
            }
            // An ignored or ambiguous right does not look for a date. One linked by hand has the date of its receipt.
            DateOnly? Linked(int i) => manual.FirstOrDefault(m => m.Tx.Type == held[i].Kind &&
                Names(m.Tx.ExternalId, held[i].Event, held[i].Id)).Tx is { } tx
                ? DateOnly.ParseExact(tx.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
            var asking = Enumerable.Range(0, held.Count).Where(i => held[i].Overrides is [] or [{ Action: not ("ignore" or "delete") }]).ToArray();
            var dates = PaymentDates.Resolve(ticker, txs[0].OwnerId, asking.Select(i => new PaymentRight(held[i].Event.ExDate,
                held[i].Unit, held[i].Gross, held[i].Event.Currency, held[i].Pay ?? Linked(i))).ToArray(), marketContext)
                .ToDictionary(d => asking[d.Key], d => d.Value);
            for (var index = 0; index < held.Count; index++)
            {
                var (ev, qty, kind, id, overrides, pay, unit, gross) = held[index];
                var record = ev.RecordDate ?? ev.ExDate;
                var key = $"{id}#{ev.Installment}";
                var ov = overrides.Length == 1 ? overrides[0] : null;
                string? dateSource = null;
                if (dates.TryGetValue(index, out var date)) (pay, dateSource) = date;
                var usd = ev.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);
                var rate = ov?.TaxRatePct / 100 ?? (1 - NetDividendMultiplier(ev.IsJcp, usd, ev.ExDate));
                var tax = ev.WithholdingNative ?? Math.Round(gross * rate, 8);
                var net = Math.Round(gross - tax - ev.FeesNative, 8);
                var month = pay?.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                double? fx = ev.Currency == "BRL" ? 1 : null;
                if (usd && month != null && marketContext.MonthlyUsdBrl?.TryGetValue(month, out var quote) == true && quote > 0)
                    fx = quote;
                double? total = ov?.TotalOverrideBrl ?? (fx.HasValue ? Math.Round(net * fx.Value, 2) : null);
                var links = manual.Where(m => m.Tx.Type == kind && Names(m.Tx.ExternalId, ev, id)).ToArray();
                if (links.Length == 0 && pay.HasValue && total.HasValue)
                    links = manual.Where(m => m.Tx.Type == kind && string.IsNullOrWhiteSpace(m.Tx.ExternalId) &&
                        m.Tx.Date == Iso(pay.Value) && m.Entry.NetTotalBrl == total.Value).ToArray();
                // A receipt typed by hand that is not an exact match may be this same money. The right then
                // stays without a date, as before, instead of being added to it.
                if (dateSource != null && links.Length == 0 && total is { } expected && manual.Any(m => !used.Contains(m.Tx.Id) &&
                    m.Entry.Status == "Pago" && DateOnly.ParseExact(m.Tx.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture) is var typed &&
                    typed >= ev.ExDate && (typed <= ev.ExDate.AddDays(35) || typed <= pay!.Value.AddDays(5)) &&
                    PaymentDates.SameMoney(m.Entry.NetTotalBrl, expected)))
                {
                    (pay, dateSource) = (null, null);
                    if (usd) (fx, total) = (null, ov?.TotalOverrideBrl);
                }
                var status = ov?.Action is "ignore" or "delete" ? "ignored" :
                    overrides.Length > 1 || links.Length > 1 || net < 0 || tax < 0 || ev.FeesNative < 0 || total < 0 ? "review" :
                    links.Length == 1 ? used.Add(links[0].Tx.Id) ? "linked" : "review" :
                    pay == null ? "missing_payment" : total == null ? "missing_fx" : pay > asOfDate ? "upcoming" : "paid";
                if (status == "linked")
                {
                    if (links[0].Tx.Date != (pay is { } pd ? Iso(pd) : null) || total != links[0].Entry.NetTotalBrl) Miss("receipt_mismatch");
                    var linked = links[0];
                    total = linked.Entry.NetTotalBrl;
                    entries[entries.IndexOf(linked.Entry)] = linked.Entry with { ExDate = Iso(ev.ExDate), Quantity = qty, UnitAmountNative = unit };
                }
                if (status is "review" or "missing_payment" or "missing_fx") Miss(status);
                rights.Add(new(id, ev.Installment, ev.Revision, ticker, kind, ev.Source,
                    ev.Announcement is { } announced ? Iso(announced) : null, Iso(record), Iso(ev.ExDate),
                    pay is { } payment ? Iso(payment) : null, qty, unit, gross, tax, ev.FeesNative, net, ev.Currency,
                    fx, usd && fx != null ? marketContext.FxSource : null, usd && fx != null ? month : null, total, status,
                    status == "linked" ? links[0].Tx.Id : null, ov?.Id, ev.WithholdingNative == null && ov?.TaxRatePct == null, dateSource));
                if (status is not ("paid" or "upcoming")) continue;
                entries.Add(new(key, Iso(pay!.Value), Iso(ev.ExDate), ticker, assetClass, kind, qty, unit, ev.Currency, fx ?? 0,
                    total!.Value, ev.Source, string.IsNullOrWhiteSpace(ev.Label) ? kind : ev.Label, status == "paid" ? "Pago" : "A Receber"));
            }
        }
        var cutoff12m = asOfDate.AddMonths(-12);
        var cutoffPrev12m = asOfDate.AddMonths(-24);
        var totalAllTime = 0.0;
        var total12m = 0.0;
        var totalPrev12m = 0.0;
        var upcomingTotal = 0.0;

        var monthlyAgg = new Dictionary<string, (double Total, Dictionary<string, double> ByClass)>(StringComparer.Ordinal);
        var tickerAgg = new Dictionary<string, (string AssetClass, double AllTime, double Last12m, int Count)>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in entries)
        {
            var isUpcoming = e.Status.Equals("A Receber", StringComparison.OrdinalIgnoreCase);
            if (isUpcoming)
            {
                upcomingTotal += e.NetTotalBrl;
            }

            var ym = e.Date.Length >= 7 ? e.Date[..7] : e.ExDate[..7];
            var is12m = DateOnly.TryParseExact(e.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) &&
                        d > cutoff12m && d <= asOfDate;
            var isPrev12m = d > cutoffPrev12m && d <= cutoff12m;

            if (!isUpcoming)
            {
                totalAllTime += e.NetTotalBrl;
                if (!monthlyAgg.TryGetValue(ym, out var mAcc))
                {
                    mAcc = (0.0, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase));
                }
                mAcc.Total += e.NetTotalBrl;
                mAcc.ByClass[e.AssetClass] = Math.Round(mAcc.ByClass.GetValueOrDefault(e.AssetClass) + e.NetTotalBrl, 2);
                monthlyAgg[ym] = mAcc;

                if (is12m) total12m += e.NetTotalBrl;
                else if (isPrev12m) totalPrev12m += e.NetTotalBrl;
            }

            if (!tickerAgg.TryGetValue(e.Ticker, out var tAcc))
            {
                tAcc = (e.AssetClass, 0.0, 0.0, 0);
            }
            var paidAmount = isUpcoming ? 0.0 : e.NetTotalBrl;
            tickerAgg[e.Ticker] = (tAcc.AssetClass, tAcc.AllTime + paidAmount, tAcc.Last12m + (is12m && !isUpcoming ? e.NetTotalBrl : 0.0), tAcc.Count + 1);
        }

        var yoyGrowthPct = totalPrev12m > 0.01
            ? Math.Round(((total12m - totalPrev12m) / totalPrev12m) * 100.0, 2)
            : 0.0;
        var monthlyAvg12m = Math.Round(total12m / 12.0, 2);
        var monthlySeries = monthlyAgg
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new ConsolidatedMonthlyDividend(
                Month: kv.Key,
                TotalBrl: Math.Round(kv.Value.Total, 2),
                ByClass: kv.Value.ByClass))
            .ToList();

        var byTicker = tickerAgg
            .OrderByDescending(kv => kv.Value.AllTime)
            .Select(kv => new ConsolidatedDividendsByTicker(
                Ticker: kv.Key,
                AssetClass: kv.Value.AssetClass,
                TotalAllTimeBrl: Math.Round(kv.Value.AllTime, 2),
                Total12mBrl: Math.Round(kv.Value.Last12m, 2),
                SharePct: totalAllTime > 0.01 ? Math.Round((kv.Value.AllTime / totalAllTime) * 100.0, 2) : 0.0,
                EventsCount: kv.Value.Count))
            .ToList();

        var orderedEntries = entries
            .OrderByDescending(e => e.Date, StringComparer.Ordinal)
            .ThenBy(e => e.Ticker, StringComparer.Ordinal)
            .Take(limit)
            .ToList();

        var latest = rights.OrderByDescending(r => r.RecordDate).ToList();
        return new DividendsConsolidatedSummary(
            TotalAllTimeBrl: Math.Round(totalAllTime, 2),
            Total12mBrl: Math.Round(total12m, 2),
            MonthlyAverage12mBrl: monthlyAvg12m,
            YoyGrowthPct: yoyGrowthPct,
            ProjectedAnnualBrl: Math.Round(upcomingTotal, 2),
            MonthlySeries: monthlySeries,
            ByTicker: byTicker,
            Entries: orderedEntries,
            UpcomingTotalBrl: Math.Round(upcomingTotal, 2),
            IncomeBook: new("income.v1", Iso(cutoff12m), Iso(asOfDate), gaps.Count == 0, "announced", latest.Take(limit).ToList(),
                rights.Count, latest.Where(r => r.Status is "missing_payment" or "missing_fx" or "review").Take(500).ToList(),
                [.. gaps.Select(g => new IncomeGap(g.Key, g.Value.AssetClass, [.. g.Value.Reasons]))]));
    }

    /// Why no source confirms the income of a listed ticker, or null.
    private static string? SourceGap(string ticker, bool hasEvents, ConsolidationMarketContext? market)
    {
        if (market?.IncomeGaps?.TryGetValue(ticker, out var known) == true) return known;
        // Being in the dividend archive is not a gap by itself: the doubts tell what it did not confirm.
        return hasEvents && (market!.IncomeUnavailable?.Contains(ticker) != true || market.IncomeDoubts?.ContainsKey(ticker) == true)
            ? null : "source_unavailable";
    }

    /// <summary>
    /// Statutory net dividend multiplier:
    /// - US Stocks/REITs: 30% withholding tax (0.70)
    /// - BR JCP: 15% IR up to 2025 (0.85), 17.5% IR from 2026 onwards (0.825)
    /// - BR Dividends & FII Rendimentos: tax-exempt (1.0)
    /// </summary>
    internal static double NetDividendMultiplier(bool isJcp, bool isUsd, DateOnly exDate)
    {
        if (isUsd) return 0.70;
        if (isJcp) return exDate.Year >= 2026 ? 0.825 : 0.85;
        return 1.0;
    }

    private static double ResolveTransactionAmountBrl(
        PortfolioTransaction tx,
        double qty,
        bool isUsd,
        DateOnly txDate,
        IReadOnlyDictionary<string, double>? monthlyUsdBrl,
        double fallbackFx)
    {
        var rawTotal = Math.Abs(tx.TotalBrl) + Math.Abs(tx.FeesBrl);
        if (!isUsd) return rawTotal;
        if (tx.UnitPrice is > 0 && qty > 0)
        {
            var expectedNative = qty * tx.UnitPrice.Value;
            if (expectedNative > 0 && Math.Abs(Math.Abs(tx.TotalBrl) - expectedNative) / expectedNative < 0.05)
            {
                var txFx = ResolveMonthlyPrice(monthlyUsdBrl, txDate) ?? fallbackFx;
                return (expectedNative + Math.Abs(tx.FeesBrl)) * txFx;
            }
        }
        return rawTotal;
    }

    private static double? ResolveLastTransactionUnitPrice(
        IReadOnlyList<PortfolioTransaction> orderedTxs,
        DateOnly cutoffDate)
    {
        double? last = null;
        foreach (var tx in orderedTxs)
        {
            if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                continue;
            if (d > cutoffDate) break;
            if (tx.UnitPrice is > 0) last = tx.UnitPrice.Value;
        }
        return last;
    }

    private static Dictionary<string, double> BuildSplitFactorByMonth(
        IReadOnlyList<PortfolioTransaction> orderedAssetTxs,
        IReadOnlyList<HistoricalSplitEvent>? corporateSplits)
    {
        var map = new Dictionary<string, double>(StringComparer.Ordinal);
        if (corporateSplits is { Count: > 0 })
        {
            foreach (var sp in corporateSplits)
            {
                if (sp.Factor <= 0 || Math.Abs(sp.Factor - 1.0) < 0.005) continue;
                var ym = $"{sp.ExDate.Year:D4}-{sp.ExDate.Month:D2}";
                map[ym] = map.GetValueOrDefault(ym, 1.0) * sp.Factor;
            }
        }

        // Also respect user-recorded Desdobramento / Grupamento when no corporate split exists for that month
        foreach (var tx in orderedAssetTxs)
        {
            if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                continue;
            var ym = $"{d.Year:D4}-{d.Month:D2}";
            if (map.ContainsKey(ym)) continue;

            if (tx.Type.Equals("Desdobramento", StringComparison.OrdinalIgnoreCase) && tx.EventFactor is > 1.01)
            {
                map[ym] = tx.EventFactor.Value;
            }
            else if (tx.Type.Equals("Grupamento", StringComparison.OrdinalIgnoreCase) && tx.EventFactor is > 0)
            {
                map[ym] = tx.EventFactor.Value < 1.0 ? tx.EventFactor.Value : 1.0 / tx.EventFactor.Value;
            }
        }

        return map;
    }
}
