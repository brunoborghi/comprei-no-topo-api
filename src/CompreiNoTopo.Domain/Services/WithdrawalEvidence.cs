namespace CompreiNoTopo.Domain.Services;

// Documented principal only. No estimation from a redemption amount.
public sealed record WithdrawalEvidence(string Account, string Contract, string Lot, string Movement,
    DateOnly Date, decimal? OpeningPrincipal, decimal? RedeemedPrincipal, decimal? Yield,
    decimal? Tax, decimal? Fees, decimal? NetCredit, decimal? ClosingPrincipal, string Document)
{
    public static string Check(string account, string contract, string lot, decimal originalPrincipal,
        IReadOnlyList<WithdrawalEvidence> rows)
    {
        if (rows.Count == 0 || originalPrincipal <= 0) return "missing_lot";
        var ids = new HashSet<string>();
        var previous = originalPrincipal;
        DateOnly? day = null;
        foreach (var row in rows)
        {
            if (row.Account != account || row.Contract != contract || row.Lot != lot ||
                new[] { account, contract, lot, row.Movement, row.Document }.Any(string.IsNullOrWhiteSpace) ||
                !ids.Add(row.Movement) || row.Date == default || row.Date < day) return "review_identity";
            if (row.OpeningPrincipal != previous || row.RedeemedPrincipal is null or <= 0 ||
                row.ClosingPrincipal is null or < 0 || previous - row.RedeemedPrincipal != row.ClosingPrincipal)
                return "review_principal";
            if (row.Yield is null or < 0 || row.Tax is null or < 0 || row.Fees is null or < 0 ||
                row.NetCredit is null or < 0 || row.RedeemedPrincipal + row.Yield - row.Tax - row.Fees != row.NetCredit)
                return "review_credit";
            previous = row.ClosingPrincipal.Value;
            day = row.Date;
        }
        return "consistent";
    }
}
