namespace CompreiNoTopo.Application.UseCases.Portfolio;

// Isolated what-if scenario for resident individuals. No ledger, document, payment
// or carry-forward is read or updated. Never use this as a TaxReport assessment.
public sealed record TaxScenario(int Year, int Month, string Category, decimal? Sales,
    decimal? Cost, decimal? SellingFees, decimal? PriorLoss)
{
    public TaxIllustration? Calculate(DateOnly today)
    {
        static bool Invalid(decimal? v) => v is null or < 0 or > 999_999_999_999.99m ||
                                            decimal.Round(v.Value, 2) != v;
        if (Year is not (2025 or 2026) || Month is < 1 or > 12 ||
            new DateOnly(Year, Month, 1) > today ||
            Category is not ("stock" or "day_trade" or "fii") ||
            Invalid(Sales) || Invalid(Cost) || Invalid(SellingFees) || Invalid(PriorLoss) ||
            Sales == 0 || Cost == 0) return null;

        var result = Sales!.Value - Cost!.Value - SellingFees!.Value;
        var rate = Category == "stock" ? 15m : 20m;
        var exemptGain = Category == "stock" && Sales <= 20_000m && result > 0 ? result : 0m;
        var beforeLoss = Math.Max(0m, result - exemptGain);
        var used = Math.Min(PriorLoss!.Value, beforeLoss);
        var basis = beforeLoss - used;
        return new(result, exemptGain, used, PriorLoss.Value - used + Math.Max(0m, -result), basis,
            rate, decimal.Round(basis * rate / 100m, 2, MidpointRounding.AwayFromZero));
    }
}

public sealed record TaxIllustration(decimal Result, decimal ExemptGain, decimal AppliedLoss,
    decimal RemainingLoss, decimal Basis, decimal RatePercent, decimal EstimatedBeforeCredits);
