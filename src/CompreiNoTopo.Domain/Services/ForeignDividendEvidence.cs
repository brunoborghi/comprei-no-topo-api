namespace CompreiNoTopo.Domain.Services;

// Audit only. This service neither estimates tax nor creates portfolio transactions.
public sealed record ForeignDistribution(string Instrument, string EventId, string Part,
    DateOnly? ExDate, DateOnly? RecordDate, DateOnly PaymentDate, string Currency,
    decimal UnitGross, string IssuerSource);

public sealed record CustodyCredit(string Instrument, string EventId, string Part, string CreditId,
    DateOnly CreditDate, string Currency, decimal Units, decimal Gross, decimal? Tax,
    decimal? Fees, decimal? BrlPerUnit, DateOnly? FxDate, string FxSource, decimal NetBrl,
    string StatementSource);

public sealed record ForeignCheck(string Status, decimal? Gross = null, decimal? Net = null,
    decimal? Converted = null);

public static class ForeignDividendEvidence
{
    // Pass all credits for one account. Amounts never establish identity.
    public static ForeignCheck Check(ForeignDistribution item, decimal? eligibleUnits,
        string? positionSource, IReadOnlyList<CustodyCredit> credits)
    {
        if (new[] { item.Instrument, item.EventId, item.Part, item.IssuerSource }.Any(string.IsNullOrWhiteSpace)
            || item.ExDate is null || item.RecordDate is null || item.UnitGross <= 0 ||
            item.RecordDate > item.PaymentDate || item.Currency != "USD")
            return new("review_event");
        var rows = credits.Where(c => c.Instrument == item.Instrument && c.EventId == item.EventId &&
            c.Part == item.Part).ToArray();
        if (rows.Length == 0) return new("missing_custody");
        if (rows.Length != 1 || string.IsNullOrWhiteSpace(rows[0].CreditId) ||
            credits.Count(c => c.CreditId == rows[0].CreditId) != 1) return new("ambiguous");
        var row = rows[0];
        if (row.Currency != item.Currency || row.CreditDate < item.PaymentDate ||
            string.IsNullOrWhiteSpace(row.StatementSource)) return new("review_custody");
        if (eligibleUnits is null or <= 0 || eligibleUnits != row.Units ||
            string.IsNullOrWhiteSpace(positionSource)) return new("review_position");
        var gross = row.Units * item.UnitGross;
        if (gross != row.Gross) return new("review_gross", gross);
        if (row.Tax is null or < 0 || row.Fees is null or < 0 || row.Tax + row.Fees > gross)
            return new("review_deductions", gross);
        var net = gross - row.Tax.Value - row.Fees.Value;
        if (row.BrlPerUnit is null or <= 0 || row.FxDate is null || string.IsNullOrWhiteSpace(row.FxSource))
            return new("missing_fx", gross, net);
        var converted = net * row.BrlPerUnit.Value;
        return new(row.NetBrl >= 0 && Math.Abs(converted - row.NetBrl) <= 0.01m
            ? "consistent" : "review_brl", gross, net, converted);
    }
}
