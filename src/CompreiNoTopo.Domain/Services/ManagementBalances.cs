using System.Globalization;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

public sealed record ManagementBalance(decimal? Balance, string? Estimate);

public static class ManagementBalances
{
    // rows is the full active ledger for this report, including the counterparties of conversions.
    public static Dictionary<string, ManagementBalance> Resolve(ReturnSeries series,
        IReadOnlyList<PortfolioTransaction> rows, ConsolidationMarketContext? context, PortfolioAsset? position = null)
    {
        var result = new Dictionary<string, ManagementBalance>();
        var key = series.Key;
        var needsLedger = series.Points.Any(p => p.Input.Gap is "unsupported_book" or "conversion_basis"
            or "missing_close" or "split_basis");
        var trades = needsLedger ? rows.Where(t => string.Equals(t.Ticker?.Trim(), key, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Date, StringComparer.Ordinal).ToArray() : [];
        var groups = trades.ToLookup(t => t.Date[..7]);
        var roundedExit = series.Points.Any(p => p.Input.Gap == "unsupported_book") && RoundedExit(trades, position);
        var splits = context?.CorporateSplitsByTicker?.GetValueOrDefault(key);
        ReturnInput? previous = null;
        decimal quantity = 0;
        foreach (var point in series.Points)
        {
            var input = point.Input;
            var month = input.Month;
            var activity = groups[month];
            foreach (var trade in activity)
            {
                var qty = Math.Abs((decimal)(trade.Quantity ?? 0));
                quantity = trade.Type switch
                {
                    "Compra" or "Aporte" => quantity + qty,
                    "Venda" or "Retirada" => quantity - qty,
                    "Grupamento" when trade.EventFactor > 1 => quantity / (decimal)trade.EventFactor.Value,
                    "Grupamento" when trade.EventFactor > 0 => quantity * (decimal)trade.EventFactor.Value,
                    "Grupamento" => quantity - qty,
                    "Desdobramento" or "Bonificação" or "Bonificacao" => trade.EventFactor > 0
                        ? quantity * (decimal)trade.EventFactor.Value : quantity + qty,
                    _ => quantity
                };
            }
            result[month] = ResolveMonth();
            previous = input;

            ManagementBalance ResolveMonth()
            {
                if (input.Balance < 0 || input.Capital < 0 && input.Gap != "unsupported_book") return new(null, null);
                if (input.Gap == "unsupported_book")
                    return roundedExit && string.CompareOrdinal(month, trades[^1].Date[..7]) >= 0
                        ? new(0, "rounded_exit") : new(null, null);
                if (input.Gap == "conversion_basis")
                {
                    var legs = activity.Where(t => t.Group == "Conversão").ToArray();
                    if (legs.Length == 0 || !legs.All(t => Paired(t, rows))) return new(null, null);
                    if (input.Balance.HasValue) return new(input.Balance, "paired_conversion");
                }
                else if (input.Gap is null or "income_coverage")
                    return new(input.Balance, input.Estimate);
                else if (input.Gap is not ("missing_close" or "split_basis"))
                    return new(null, null);

                if (input.Source == "closed" && quantity == 0) return new(0, "closed_position");
                if (trades.Length == 0 || quantity < 0) return new(null, null);
                var first = trades[0];
                var cls = PortfolioConstants.NormalizeAssetClass(first.AssetClass);
                if (quantity > 0 && (cls is "FIIs" or "Ações BR") &&
                    context?.EstimatedMonths?.GetValueOrDefault((key, month)) is { Close: > 0 } proof)
                    return new(quantity * proof.Close, "documented_close");

                // One adjacent month at most, no transactions or corporate events. Never roll an estimate forward.
                if (input.Gap == "missing_close" && previous is { Balance: > 0, Source: "close", Estimate: null, Gap: null or "income_coverage" }
                    && !activity.Any() && input.Flow == 0 && input.Capital == previous.Capital &&
                    DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date) &&
                    previous.Month == date.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture) &&
                    splits?.Any(e => e.ExDate.Year == date.Year && e.ExDate.Month == date.Month) != true)
                    return new(previous.Balance, "prior_close");

                // Splits change units, not aggregate acquisition cost. Do not multiply an opaque adjusted
                // quote by a second factor. Capital comes from the transaction ledger in BRL (including FX).
                if (input.Capital is > 0 && (quantity > 0 || cls is "Previdência / Outros" or "Renda Fixa"))
                    return new(input.Capital, input.Gap switch
                    {
                        "split_basis" => "split_cost",
                        "conversion_basis" => "conversion_cost",
                        _ => "ledger_cost"
                    });
                return new(null, null);
            }
        }
        return result;
    }

    private static bool Paired(PortfolioTransaction leg, IReadOnlyList<PortfolioTransaction> rows)
    {
        var pair = rows.Where(t => t.Group == "Conversão" && t.Date == leg.Date && t.OwnerId == leg.OwnerId &&
            Math.Abs((decimal)t.TotalBrl - (decimal)leg.TotalBrl) <= 0.01m).Take(3).ToArray();
        return pair.Length == 2 && pair.Count(t => t.Type == "Compra") == 1 && pair.Count(t => t.Type == "Venda") == 1 &&
            pair.All(t => t.Quantity > 0 && t.TotalBrl > 0 && !string.IsNullOrWhiteSpace(t.Ticker)) &&
            !string.Equals(pair[0].Ticker, pair[1].Ticker, StringComparison.OrdinalIgnoreCase) &&
            Math.Abs((decimal)pair[0].TotalBrl - (decimal)pair[1].TotalBrl) <= 0.01m;
    }

    private static bool RoundedExit(PortfolioTransaction[] trades, PortfolioAsset? position)
    {
        // Imported fractional shares only. Require half a reported sale unit and amount confirmation within one cent.
        if (trades.Length < 2 || position is not (null or { Quantity: 0, BalanceBrl: 0 }) ||
            trades[^1].Type != "Venda" || trades.Take(trades.Length - 1).Any(t => t.Type != "Compra") ||
            trades.Any(t => t.Currency != "USD" || t.AssetClass != trades[0].AssetClass || t.Quantity is not > 0 ||
                t.Group == "Conversão" || t.ExternalId?.StartsWith("inv10:", StringComparison.Ordinal) != true)) return false;
        decimal sold = (decimal)trades[^1].Quantity!.Value;
        decimal bought = trades.Take(trades.Length - 1).Sum(t => (decimal)t.Quantity!.Value);
        var excess = sold - bought;
        var scale = sold.ToString("0.############################", CultureInfo.InvariantCulture).Split('.') is [_, var fraction] ? fraction.Length : 0;
        // A whole-unit sale loses its trailing decimal places on import. Require fractional purchases
        // and cap the residual at one per mille even when the unit price is extremely small.
        if (scale == 0 && (excess > bought / 1000m || bought == decimal.Truncate(bought))) return false;
        return trades[^1].UnitPrice is > 0 && Math.Abs(Math.Abs((decimal)trades[^1].TotalBrl) - bought * (decimal)trades[^1].UnitPrice!.Value) <= 0.01m &&
            excess > 0 && excess <= 0.5m / (decimal)Math.Pow(10, scale);
    }
}
