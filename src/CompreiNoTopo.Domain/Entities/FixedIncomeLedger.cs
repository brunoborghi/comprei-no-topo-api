namespace CompreiNoTopo.Domain.Entities;

// A statement can certify the net value without disclosing the corresponding gross or tax basis.
public sealed record StatementClose(DateOnly Day, double NetBrl, double? GrossBrl = null);
public sealed record Withholding(string ExternalId, double GrossBrl, double NetBrl,
    double IrBrl, double IofBrl, bool Reinvested = false);
public sealed record OpeningLot(string ExternalId, DateOnly? Acquired = null,
    double? PrincipalBrl = null, double? GrossBrl = null);
public sealed record FixedIncomeStatement(List<StatementClose> Closes, List<Withholding> Withheld,
    OpeningLot? Opening = null);

public sealed record FixedIncomeLot(string Id, DateOnly Recorded, DateOnly? Acquired,
    double? OriginalPrincipalBrl, double RemainingBasisBrl, double GrossBrl, double GainBrl,
    double EstimatedIrBrl, double EstimatedIofBrl, double EstimatedNetBrl);
public sealed record LotRedemption(string LotId, DateOnly? Acquired, double? OriginalPrincipalBrl, double GrossBrl, double ReleasedBasisBrl,
    double? AllocatedIrBrl, double? AllocatedIofBrl);
public sealed record FixedIncomeWithdrawal(string Id, DateOnly Day, Withholding? Statement,
    List<LotRedemption> Allocations);
// Money the contract paid along the way. Only the income is taxed, on the day it was paid, at the age of each lot.
// Estimate over the amount recorded, which the balance also takes as gross.
public sealed record FixedIncomePayment(string Id, DateOnly Day, string Type, double PaidBrl, double PrincipalBrl,
    double IncomeBrl, double EstimatedIrRatePct, double EstimatedIrBrl, double EstimatedIofBrl, double EstimatedNetBrl);
public sealed record FixedIncomeLedger(DateOnly AsOf, List<FixedIncomeLot> Lots,
    List<FixedIncomeWithdrawal> Withdrawals, List<StatementClose> Statements,
    double EstimatedIrBrl, double EstimatedIofBrl, double? OfficialDeductionBrl, bool IncompleteBasis,
    // Absent when the contract paid nothing, so a ledger written before this field reads the same.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    List<FixedIncomePayment>? Payments = null);
