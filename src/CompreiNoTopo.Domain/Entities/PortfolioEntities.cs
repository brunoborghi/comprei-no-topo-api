namespace CompreiNoTopo.Domain.Entities;

public sealed record YieldCurveConfig(
    string CurveType,
    double RateValue,
    string? Benchmark = null);

public sealed record AssetDisplayProfile(
    string ProfileKind,
    bool HasUnitPrice,
    bool HasQuantity,
    bool HasAvgPrice,
    bool HasDailyChange,
    bool HasGrossAndNetYield,
    bool HasScore,
    bool HasValuation,
    bool HasMultiples,
    bool HasDividends,
    bool HasAiAnalysis,
    bool HasLiveChart,
    List<string> Tabs);

public sealed record PortfolioAsset(
    string Id,
    string OwnerId,
    string Ticker,
    string Name,
    string AssetClass,
    string Sector,
    string Currency,
    double Quantity,
    double AvgPrice,
    double CurrentPrice,
    double FxRate,
    double BalanceBrl,
    double InvestedBrl,
    double? TargetPct = null,
    string? CustomProductId = null,
    YieldCurveConfig? YieldCurve = null,
    string? UpdatedAt = null,
    double? ManualBalanceBrl = null,
    AssetDisplayProfile? DisplayProfile = null,
    double? DailyChangePct = null,
    double? InvestedNative = null,
    double? BalanceNative = null,
    double? GrossProfitBrl = null,
    double? GrossProfitPct = null,
    double? EstimatedIrRatePct = null,
    double? EstimatedIrBrl = null,
    double? NetBalanceBrl = null,
    double? NetProfitBrl = null,
    double? NetProfitPct = null,
    double? VariationPct = null,
    double? ProfitabilityPct = null,
    double? TotalDividendsBrl = null,
    string? ProfitabilityMethod = null,
    PricingBasis? Pricing = null,
    FixedIncomeLedger? FixedIncome = null);

public sealed record PricingRevision(long Version, string Name, YieldCurveConfig? Curve, double? ManualBrl,
    double? ValueBrl, string Method, string AsOf, string? Maturity, string? ProductId);

public sealed record PricingBasis(string Method, string AsOf, double? ValueBrl, double? CostBrl,
    string? Reason, long Version, string? Maturity, List<PricingRevision> History,
    string Currency = "BRL", string Model = "pricing.v1", string? EstimatedAfter = null,
    string? CostEstimate = null);

public sealed record PortfolioTransaction(
    string Id,
    string OwnerId,
    string Date,
    string Group,
    string Type,
    string? Ticker,
    string AssetClass,
    double? Quantity,
    double? UnitPrice,
    double TotalBrl,
    double FeesBrl,
    string Status,
    string Notes,
    string? CustomProductId = null,
    YieldCurveConfig? YieldCurve = null,
    string? CreatedAt = null,
    string? UpdatedAt = null,
    string Currency = "BRL",
    string? ExternalId = null,
    double? EventFactor = null);

public sealed record CustomProduct(
    string Id,
    string OwnerId,
    string Code,
    string Name,
    string Category,
    string Institution,
    string CurveType,
    double RateValue,
    string? TaxRegime = null,
    string? Notes = null,
    // Null keeps the rule inferred from the ticker.
    bool? Iof = null,
    // yyyy-MM-dd. Null: no maturity, unless the holder set one on the valuation.
    string? Maturity = null,
    // "diaria", "vencimento" or the first day it can be redeemed. Informative.
    string? Liquidity = null,
    // "bullet", "juros_periodicos" or "amortizacao". Null is bullet.
    string? Payments = null);

public sealed record PriceAlert(
    string Id,
    string OwnerId,
    string Ticker,
    string RuleType,
    double TargetValue,
    string Note,
    bool Active);

public sealed record CorporateEventOverride(
    string Id,
    string OwnerId,
    string EventKey,
    string Ticker,
    string Kind,
    string Action,
    string ExDate,
    string? PaymentDate,
    double? AmountPerShare,
    double? TotalOverrideBrl,
    double? Numerator,
    double? Denominator,
    double? TaxRatePct,
    string Notes);

public sealed record MonthlyWealthPoint(
    string Month,
    string Label,
    double WealthBrl,
    double InvestedBrl);

public sealed record AssetClassPerformanceSummary(
    string AssetClass,
    int AssetCount,
    double BalanceBrl,
    double InvestedBrl,
    double WeightPct,
    double? VariationPct,
    double? ProfitabilityPct);

public sealed record MonthlyProfitabilityPoint(
    string Month,
    string Label,
    double PortfolioTwrPct,
    double CdiTwrPct);

public sealed record ConsolidatedDividendEntry(
    string Id,
    string Date,
    string ExDate,
    string Ticker,
    string AssetClass,
    string Type,
    double Quantity,
    double UnitAmountNative,
    string Currency,
    double FxRate,
    double NetTotalBrl,
    string Source,
    string Label,
    string Status = "Pago");

public sealed record ConsolidatedDividendsByTicker(
    string Ticker,
    string AssetClass,
    double TotalAllTimeBrl,
    double Total12mBrl,
    double SharePct,
    int EventsCount);

public sealed record ConsolidatedMonthlyDividend(
    string Month,
    double TotalBrl,
    Dictionary<string, double> ByClass);

public sealed record IncomeRight(
    string EventId, string Installment, int Revision, string Ticker, string Type, string Source,
    string? Announcement, string RecordDate, string ExDate, string? PaymentDate,
    double Quantity, double UnitNative, double GrossNative, double WithholdingNative, double FeesNative,
    double NetNative, string Currency, double? Fx, string? FxSource, string? FxMonth, double? NetBrl,
    string Status, string? TransactionId, string? OverrideId, bool EstimatedTax,
    // Where the date came from when the source of the event has none.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? PaymentDateSource = null);

public sealed record IncomeBook(string Version, string FromExclusive, string Through, bool Complete,
    string ProjectionMethod, List<IncomeRight> Rights,
    // Rights before the cut, and the ones of the whole history that still wait for a date, FX or review.
    int? RightsTotal = null, List<IncomeRight>? Unresolved = null,
    // Complete is this list empty. Null in a book saved before it.
    List<IncomeGap>? Gaps = null);

/// One asset whose income is not known in full while it was held, and why.
public sealed record IncomeGap(string Ticker, string AssetClass, string[] Reasons);

public sealed record DividendsConsolidatedSummary(
    double TotalAllTimeBrl,
    double Total12mBrl,
    double MonthlyAverage12mBrl,
    double YoyGrowthPct,
    double ProjectedAnnualBrl,
    List<ConsolidatedMonthlyDividend> MonthlySeries,
    List<ConsolidatedDividendsByTicker> ByTicker,
    List<ConsolidatedDividendEntry> Entries,
    double UpcomingTotalBrl = 0.0, IncomeBook? IncomeBook = null);

public sealed record PortfolioConsolidatedSummary(
    double TotalBalanceBrl,
    double TotalInvestedBrl,
    double TotalProfitBrl,
    double TotalProfitPct,
    string? FirstTransactionDate,
    List<MonthlyWealthPoint> MonthlyHistory,
    string UpdatedAt,
    double? TotalVariationPct = null,
    double? TotalProfitabilityPct = null,
    List<AssetClassPerformanceSummary>? ClassSummaries = null,
    List<MonthlyProfitabilityPoint>? MonthlyProfitability = null,
    DividendsConsolidatedSummary? DividendsSummary = null,
    CompreiNoTopo.Domain.Services.ReturnReport? Returns = null,
    [property: System.Text.Json.Serialization.JsonIgnore] CompreiNoTopo.Domain.Services.ReturnReport? PriorReturns = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public string? DividendRelease { get; init; }
    public string? PreviousReturnsRevision => PriorReturns?.Revision;
    // Absent means not calculated for this revision.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CompreiNoTopo.Domain.Services.WealthPeak? WealthPeak { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CompreiNoTopo.Domain.Services.MaxDrawdown? MaxDrawdown { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? FromPeakPct { get; init; }
    // The daily series was too large to store. Only ever true.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? WealthDailyUnavailable { get; init; }
    public string ReturnMethod => Returns?.Method ?? "legacy_unverified";
}

/// <summary>Official value of one plan unit at the close of a month. Private to the owner.</summary>
public sealed record PlanQuote(string OwnerId, string Ticker, DateOnly Day, decimal Quote);

public sealed record PortfolioSnapshot(
    string OwnerId,
    List<PortfolioAsset> Assets,
    List<PortfolioTransaction> Transactions,
    List<CustomProduct> CustomProducts,
    List<PriceAlert> PriceAlerts,
    List<CorporateEventOverride> CorporateEventOverrides,
    Dictionary<string, double> ClassTargets,
    string ExportedAt,
    PortfolioConsolidatedSummary? ConsolidatedSummary = null,
    PortfolioCoverage? Coverage = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CompreiNoTopo.Domain.Services.ManagementComparison? ManagementComparison { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<CompreiNoTopo.Domain.Services.LiquidityNotice>? LiquidityNotices { get; init; }
    // Read with the portfolio and never stored with it, as the notices above.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<CompreiNoTopo.Domain.Services.SourceNotice>? SourceNotices { get; init; }
    public CompreiNoTopo.Domain.Services.FireReference? Fire { get; init; }
    public CompreiNoTopo.Domain.Services.RiskReport? Risk { get; init; }
    // Part of the audited book, but never published with it.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<PlanQuote> PlanQuotes { get; init; } = [];
}

public sealed record PortfolioCoverage(
    long Revision, long? ProjectionRevision, int TransactionCount, int AssetCount,
    int Rejected, bool Complete, string Status)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ReadToken { get; init; }
    public long TargetRevision { get; init; }
    public DateTimeOffset? LastProjectionAt { get; init; }
    public long ImportEpoch { get; init; }
    public string? RestoreId { get; init; }
    public bool ResetEnabled { get; init; }
    public string? ResetPreview => ReadToken == null ? null :
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ReadToken)));
}

public sealed record SharedMarketSnapshot(
    string SnapshotKey,
    string Source,
    Dictionary<string, object?> Summary,
    int RecordCount,
    string? UpdatedBy,
    string UpdatedAt);

public sealed record SharedCatalogEntry(
    string Ticker,
    string Name,
    string AssetClass,
    string Sector,
    string Currency,
    string? UpdatedBy,
    string UpdatedAt);
