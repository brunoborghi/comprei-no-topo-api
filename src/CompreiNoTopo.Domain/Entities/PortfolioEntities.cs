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
    string? ProfitabilityMethod = null);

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
    string? Notes = null);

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
    double VariationPct,
    double ProfitabilityPct);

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

public sealed record DividendsConsolidatedSummary(
    double TotalAllTimeBrl,
    double Total12mBrl,
    double MonthlyAverage12mBrl,
    double YoyGrowthPct,
    double ProjectedAnnualBrl,
    List<ConsolidatedMonthlyDividend> MonthlySeries,
    List<ConsolidatedDividendsByTicker> ByTicker,
    List<ConsolidatedDividendEntry> Entries,
    double UpcomingTotalBrl = 0.0);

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
    DividendsConsolidatedSummary? DividendsSummary = null);

public sealed record PortfolioSnapshot(
    string OwnerId,
    List<PortfolioAsset> Assets,
    List<PortfolioTransaction> Transactions,
    List<CustomProduct> CustomProducts,
    List<PriceAlert> PriceAlerts,
    List<CorporateEventOverride> CorporateEventOverrides,
    Dictionary<string, double> ClassTargets,
    string ExportedAt,
    PortfolioConsolidatedSummary? ConsolidatedSummary = null);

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

public sealed record SystemConfigSnapshot(
    string SchemaVersion,
    bool MaintenanceMode,
    string? UpdatedBy,
    string UpdatedAt);
