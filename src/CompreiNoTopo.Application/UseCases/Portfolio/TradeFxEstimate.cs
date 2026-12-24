namespace CompreiNoTopo.Application.UseCases.Portfolio;

// Scenario only. Never persisted as broker evidence.
public sealed record TradeFxEstimate(DateOnly Day, decimal Usd, decimal? Rate, decimal? EstimatedBrl)
{
    public const string Source = "BCB.PTAX.cotacaoVenda.trade-date";

    public static TradeFxEstimate Calculate(DateOnly tradeDate, decimal nativeAmount,
        IReadOnlyDictionary<DateOnly, decimal> sales)
    {
        if (nativeAmount <= 0) throw new ArgumentOutOfRangeException(nameof(nativeAmount));
        if (!sales.TryGetValue(tradeDate, out var rate) || rate <= 0)
            return new(tradeDate, nativeAmount, null, null);
        return new(tradeDate, nativeAmount, rate,
            decimal.Round(nativeAmount * rate, 2, MidpointRounding.AwayFromZero));
    }
}
