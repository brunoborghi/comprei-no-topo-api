using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

/// A held position whose contract cannot be redeemed yet. It informs: nothing is refused or withheld because of it.
/// Reason is "maturity" (only at maturity) or "grace_period" (from a stated day on).
public sealed record LiquidityNotice(string Ticker, string ContractId, string Reason, string RedeemableFrom)
{
    // Read on the day of the request and never stored: the notice ends by itself when the day comes.
    public static PortfolioSnapshot Attach(PortfolioSnapshot book, DateOnly today)
    {
        var notices = Build(book, today);
        return notices.Count == 0 ? book : book with { LiquidityNotices = notices };
    }

    public static List<LiquidityNotice> Build(PortfolioSnapshot book, DateOnly today)
    {
        var notices = new List<LiquidityNotice>();
        foreach (var asset in book.Assets.Where(a => a.AssetClass == "Renda Fixa"))
        {
            if (FixedIncomeYieldEngine.Contract(book.CustomProducts, asset.OwnerId, asset.CustomProductId, asset.Ticker)
                is not { Liquidity: { } liquidity } paper || liquidity == "diaria") continue;
            var atMaturity = liquidity == "vencimento";
            // The date the holder set on the valuation wins over the contract's, as it does for the balance.
            var from = atMaturity ? asset.Pricing?.Maturity ?? paper.Maturity : liquidity;
            if (DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && today < day)
                notices.Add(new(asset.Ticker, paper.Id, atMaturity ? "maturity" : "grace_period", from!));
        }
        return notices;
    }
}
