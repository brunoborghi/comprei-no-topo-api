using System.Globalization;
using System.Text.RegularExpressions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

public static partial class PortfolioConsolidationEngine
{
    [GeneratedRegex(@"[^a-zA-Z0-9_-]")]
    private static partial Regex InvalidDocIdChars();

    public static string SanitizeDocId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Guid.NewGuid().ToString("N")[..16];
        }

        var cleaned = InvalidDocIdChars().Replace(raw.Trim(), "_");
        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }

    public static string BuildDeduplicationKey(PortfolioTransaction tx)
    {
        if (!string.IsNullOrWhiteSpace(tx.ExternalId))
        {
            return $"ext:{tx.ExternalId.Trim().ToLowerInvariant()}";
        }

        var ticker = (tx.Ticker ?? string.Empty).Trim().ToUpperInvariant();
        var qty = Math.Round(tx.Quantity ?? 0, 6).ToString("0.######", CultureInfo.InvariantCulture);
        var price = Math.Round(tx.UnitPrice ?? 0, 4).ToString("0.####", CultureInfo.InvariantCulture);
        var total = Math.Round(tx.TotalBrl, 2).ToString("0.00", CultureInfo.InvariantCulture);
        return $"{tx.Date.Trim()}|{tx.Type.Trim().ToUpperInvariant()}|{ticker}|{qty}|{price}|{total}";
    }

    public static (List<PortfolioTransaction> NewItems, int SkippedDuplicates) DeduplicateTransactions(
        IEnumerable<PortfolioTransaction> existing,
        IEnumerable<PortfolioTransaction> incoming)
    {
        var seenExternalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existingCompositeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var tx in existing)
        {
            var key = BuildDeduplicationKey(tx);
            if (!string.IsNullOrWhiteSpace(tx.ExternalId))
            {
                seenExternalIds.Add(key);
            }
            else
            {
                existingCompositeCounts[key] = existingCompositeCounts.TryGetValue(key, out var count) ? count + 1 : 1;
            }
        }

        var newItems = new List<PortfolioTransaction>();
        var skipped = 0;

        foreach (var tx in incoming)
        {
            var key = BuildDeduplicationKey(tx);
            if (!string.IsNullOrWhiteSpace(tx.ExternalId))
            {
                if (seenExternalIds.Add(key))
                {
                    newItems.Add(tx);
                }
                else
                {
                    skipped++;
                }
            }
            else if (existingCompositeCounts.TryGetValue(key, out var remaining) && remaining > 0)
            {
                existingCompositeCounts[key] = remaining - 1;
                skipped++;
            }
            else
            {
                newItems.Add(tx);
            }
        }

        return (newItems, skipped);
    }

    private static int GetSameDaySortRank(string type) => type.Trim().ToLowerInvariant() switch
    {
        "compra" or "aporte" => 0,
        "bonificação" or "bonificacao" or "desdobramento" or "grupamento" => 1,
        "venda" or "retirada" => 2,
        _ => 3
    };

    public static List<PortfolioAsset> ConsolidatePositions(
        string ownerId,
        IEnumerable<PortfolioTransaction> transactions,
        IReadOnlyDictionary<string, PortfolioAsset>? existingAssets = null)
    {
        var ordered = transactions
            .Where(t => !string.IsNullOrWhiteSpace(t.Ticker))
            .OrderBy(t => t.Date, StringComparer.Ordinal)
            .ThenBy(t => GetSameDaySortRank(t.Type))
            .ThenBy(t => t.CreatedAt ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        var accumulators = new Dictionary<string, PositionAccumulator>(StringComparer.OrdinalIgnoreCase);

        foreach (var tx in ordered)
        {
            var ticker = tx.Ticker!.Trim().ToUpperInvariant();
            var normalizedClass = PortfolioConstants.NormalizeAssetClass(tx.AssetClass);
            var normalizedCurrency = PortfolioConstants.NormalizeCurrency(tx.Currency, tx.AssetClass);

            if (!accumulators.TryGetValue(ticker, out var acc))
            {
                PortfolioAsset? prev = null;
                existingAssets?.TryGetValue(ticker, out prev);
                var resolvedCurrency = !string.IsNullOrWhiteSpace(tx.Currency)
                    ? normalizedCurrency
                    : (prev?.Currency ?? normalizedCurrency);

                acc = new PositionAccumulator(
                    Ticker: ticker,
                    Name: prev?.Name ?? ticker,
                    AssetClass: string.IsNullOrWhiteSpace(tx.AssetClass) ? (prev?.AssetClass ?? "Ações BR") : normalizedClass,
                    Sector: prev?.Sector ?? "Outros",
                    Currency: resolvedCurrency,
                    CurrentPrice: prev?.CurrentPrice ?? 0,
                    FxRate: prev?.FxRate > 0 ? prev.FxRate : 1.0,
                    TargetPct: prev?.TargetPct,
                    CustomProductId: tx.CustomProductId ?? prev?.CustomProductId,
                    YieldCurve: tx.YieldCurve ?? prev?.YieldCurve);
                accumulators[ticker] = acc;
            }

            var qty = Math.Abs(tx.Quantity ?? 0);
            var totalWithFees = Math.Abs(tx.TotalBrl) + Math.Abs(tx.FeesBrl);

            if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
            {
                if (qty > 0)
                {
                    acc.Quantity += qty;
                    acc.InvestedBrl += totalWithFees;
                    acc.AvgPrice = acc.Quantity > 0 ? acc.InvestedBrl / acc.Quantity : 0;
                    if (acc.CurrentPrice <= 0 && tx.UnitPrice is > 0)
                    {
                        acc.CurrentPrice = tx.UnitPrice.Value;
                    }
                }
            }
            else if (tx.Type.Equals("Venda", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Retirada", StringComparison.OrdinalIgnoreCase))
            {
                if (qty > 0 && acc.Quantity > 0)
                {
                    var soldQty = Math.Min(qty, acc.Quantity);
                    var proportionRemaining = (acc.Quantity - soldQty) / acc.Quantity;
                    acc.Quantity = Math.Max(0, acc.Quantity - soldQty);
                    acc.InvestedBrl = acc.Quantity <= 1e-8 ? 0 : acc.InvestedBrl * proportionRemaining;
                    acc.AvgPrice = acc.Quantity <= 1e-8 ? 0 : acc.InvestedBrl / acc.Quantity;
                }
            }
            else if (tx.Type.Equals("Desdobramento", StringComparison.OrdinalIgnoreCase))
            {
                if (acc.Quantity > 0)
                {
                    if (tx.EventFactor is > 0)
                    {
                        acc.Quantity *= tx.EventFactor.Value;
                    }
                    else if (qty > 0)
                    {
                        acc.Quantity += qty;
                    }

                    acc.AvgPrice = acc.Quantity > 1e-8 ? acc.InvestedBrl / acc.Quantity : 0;
                }
            }
            else if (tx.Type.Equals("Grupamento", StringComparison.OrdinalIgnoreCase))
            {
                if (acc.Quantity > 0)
                {
                    if (tx.EventFactor is > 0 and < 1)
                    {
                        acc.Quantity *= tx.EventFactor.Value;
                    }
                    else if (tx.EventFactor is > 1)
                    {
                        acc.Quantity /= tx.EventFactor.Value;
                    }
                    else if (qty > 0)
                    {
                        acc.Quantity = Math.Max(0, acc.Quantity - qty);
                    }

                    acc.AvgPrice = acc.Quantity > 1e-8 ? acc.InvestedBrl / acc.Quantity : 0;
                }
            }
            else if (tx.Type.Equals("Bonificação", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Bonificacao", StringComparison.OrdinalIgnoreCase))
            {
                if (qty > 0)
                {
                    acc.Quantity += qty;
                    if (totalWithFees > 0)
                    {
                        acc.InvestedBrl += totalWithFees;
                    }

                    acc.AvgPrice = acc.Quantity > 1e-8 ? acc.InvestedBrl / acc.Quantity : 0;
                }
            }
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        var result = new List<PortfolioAsset>();
        foreach (var acc in accumulators.Values.Where(a => a.Quantity > 1e-8))
        {
            var effectivePrice = acc.CurrentPrice > 0 ? acc.CurrentPrice : acc.AvgPrice;
            var balanceBrl = Math.Round(acc.Quantity * effectivePrice * acc.FxRate, 2);
            result.Add(new PortfolioAsset(
                Id: SanitizeDocId(acc.Ticker),
                OwnerId: ownerId,
                Ticker: acc.Ticker,
                Name: acc.Name,
                AssetClass: acc.AssetClass,
                Sector: acc.Sector,
                Currency: acc.Currency,
                Quantity: Math.Round(acc.Quantity, 6),
                AvgPrice: Math.Round(acc.AvgPrice, 4),
                CurrentPrice: Math.Round(effectivePrice, 4),
                FxRate: acc.FxRate,
                BalanceBrl: balanceBrl,
                InvestedBrl: Math.Round(acc.InvestedBrl, 2),
                TargetPct: acc.TargetPct,
                CustomProductId: acc.CustomProductId,
                YieldCurve: acc.YieldCurve,
                UpdatedAt: now));
        }

        return result.OrderByDescending(a => a.BalanceBrl).ToList();
    }

    private sealed class PositionAccumulator(
        string Ticker,
        string Name,
        string AssetClass,
        string Sector,
        string Currency,
        double CurrentPrice,
        double FxRate,
        double? TargetPct,
        string? CustomProductId,
        YieldCurveConfig? YieldCurve)
    {
        public string Ticker { get; } = Ticker;
        public string Name { get; } = Name;
        public string AssetClass { get; } = AssetClass;
        public string Sector { get; } = Sector;
        public string Currency { get; } = Currency;
        public double Quantity { get; set; }
        public double AvgPrice { get; set; }
        public double CurrentPrice { get; set; } = CurrentPrice;
        public double FxRate { get; } = FxRate;
        public double InvestedBrl { get; set; }
        public double? TargetPct { get; } = TargetPct;
        public string? CustomProductId { get; } = CustomProductId;
        public YieldCurveConfig? YieldCurve { get; } = YieldCurve;
    }
}
