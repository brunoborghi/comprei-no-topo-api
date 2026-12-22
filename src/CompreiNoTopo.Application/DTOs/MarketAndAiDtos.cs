using System.Text.Json;

namespace CompreiNoTopo.Application.DTOs;

public sealed record LiveQuoteEntry(
    string Ticker,
    double Price,
    double? ChangePct,
    string Currency,
    string Source,
    string UpdatedAt);

public sealed record CandleBar(
    long Time,
    double Open,
    double High,
    double Low,
    double Close,
    long Volume);

public sealed record CandleResponsePayload(
    string Symbol,
    string ResolvedSymbol,
    string Name,
    string Exchange,
    string Currency,
    double? RegularMarketPrice,
    double? PreviousClose,
    double? ChangePct,
    double? DayHigh,
    double? DayLow,
    string Range,
    string Interval,
    bool IsIntraday,
    List<CandleBar> Bars,
    string FetchedAt);

public sealed record SearchResultItem(
    string Symbol,
    string DisplayTicker,
    string Name,
    string Exchange,
    string QuoteType,
    string AssetClass,
    string Currency,
    string Sector,
    double? Price = null,
    double? ChangePct = null,
    double? Volume = null,
    double? MarketCap = null);

public sealed record ServerCorporateEvent(
    string Id,
    string Ticker,
    string Kind,
    string ExDate,
    string? PaymentDate,
    double? AmountPerShare,
    double? Numerator,
    double? Denominator,
    string? SplitRatio,
    string Currency,
    string Source,
    string Label);

public sealed record CorporateEventsCacheDocument(
    string Ticker,
    IReadOnlyList<ServerCorporateEvent> Events,
    string? UpdatedAt,
    string? ChosenSource,
    string? ChosenBy,
    string? ChosenAt);

public sealed record CorporateEventsCacheWriteMeta(
    string? ChosenSource,
    string? ChosenBy,
    string? ChosenAt);

public sealed record DividendSourceProbeResult(
    string Source,
    string Status,
    int ElapsedMs,
    int EventCount,
    double PaymentDateCoveragePct,
    string? FirstExDate,
    string? LastExDate,
    string? Error,
    IReadOnlyList<ServerCorporateEvent> Events,
    bool Applicable = true,
    string? Note = null);

public sealed record DividendSourceDiagnosisPayload(
    string Ticker,
    IReadOnlyList<DividendSourceProbeResult> Sources,
    DividendSourceProbeResult Dump,
    CorporateEventsCacheDocument? Cache);

public sealed record DividendReconciliationPreview(
    string Ticker,
    string ChosenSource,
    string WindowStart,
    string WindowEnd,
    IReadOnlyList<ServerCorporateEvent> ProposedEvents,
    IReadOnlyList<ServerCorporateEvent> KeptEvents,
    IReadOnlyList<ServerCorporateEvent> RemovedEvents,
    IReadOnlyList<ServerCorporateEvent> UnreplacedExits,
    bool ExceedsEventCap,
    int ProposedCount);

public sealed record DividendReconciliationConfirmResult(
    DividendReconciliationPreview Preview,
    CorporateEventsCacheDocument Cache,
    bool MemoryInvalidated);

public sealed record DynamicAssetFundamentals(
    double? Pl,
    double? Pvp,
    double? Lpa,
    double? Vpa,
    double? ValorMercadoBi,
    double? LiquidezMediaM,
    double? RoePct,
    double? DividendYieldPct);

public sealed record DynamicAssetProfilePayload(
    string Ticker,
    string Name,
    string AssetClass,
    string Sector,
    string Exchange,
    string Currency,
    double Price,
    double? ChangePct,
    List<double> Sparkline,
    double? FiftyTwoWeekHigh,
    double? FiftyTwoWeekLow,
    double? Dy12m,
    List<double> AnnualDps5y,
    DynamicAssetFundamentals Fundamentals,
    List<ServerCorporateEvent> Events,
    string Source,
    bool BrapiEnhanced,
    string FetchedAt);

public sealed record NewsItemDto(
    string Id,
    string Title,
    string Publisher,
    string Link,
    string PublishedAt,
    string Category,
    List<string> RelatedTickers,
    string Source);

public sealed record LogoProxyResult(
    byte[]? Body,
    string ContentType);

public sealed record IssueCodeRequest(
    string ClientId,
    string RedirectUri,
    string CodeChallenge,
    string? State,
    string? Scope);

public sealed record TokenExchangeRequest(
    string? GrantType,
    string? Code,
    string? ClientId,
    string? RedirectUri,
    string? CodeVerifier);

public sealed record AnalyzeAssetRequest(
    string? Ticker,
    string? Name,
    string? AssetClass,
    string? Sector,
    double? Price,
    string? Currency,
    JsonElement? Fundamentals,
    JsonElement? Valuation,
    double? Score,
    JsonElement? DreSummary,
    bool? ForceRefresh);

public sealed record MarketBriefingRequest(
    JsonElement? Headlines,
    JsonElement? Indices,
    JsonElement? Focus,
    JsonElement? FocusSummary,
    List<string>? PortfolioTickers,
    JsonElement? AllocationSummary,
    bool? ForceRefresh);

public sealed record ImportSheetSample(
    string? SheetName,
    List<string>? Headers,
    int? RowCount,
    List<Dictionary<string, JsonElement>>? SampleRows);

public sealed record AnalyzeImportRequest(
    string? FileName,
    string? FileType,
    List<ImportSheetSample>? Sheets,
    bool? ForceRefresh);

public sealed record DumpDatasetMeta(
    string Key,
    string Label,
    string Description,
    string ExpectedFilePrefix,
    bool Loaded,
    string? FileName,
    string? IngestedAt,
    int RecordCount,
    int TickersIndexed,
    long BytesStored);

public sealed record DumpStatusSummary(
    bool DadosDeMercadoConfigured,
    int LoadedCount,
    int TotalSupported,
    int TotalRecordsIndexed,
    string UpdatedAt,
    List<DumpDatasetMeta> Datasets);

public sealed record DumpIngestJsonRequest(
    string? FileName,
    string? DatasetType,
    string? ContentBase64,
    List<JsonElement>? Lines);

public sealed record MacroCurrentRates(
    double SelicPct,
    double CdiPct,
    double Ipca12mPct,
    double UsdBrl);

public sealed record FocusExpectationRow(
    string Id,
    string Indicator,
    string Unit,
    double Y2026,
    double Y2027,
    double? Y2028,
    double? Y2029,
    double WeeklyDelta,
    string Trend4w);

public sealed record YieldCurvePoint(
    int MaturityMonths,
    string Label,
    double PreRatePct,
    double IpcaRealRatePct,
    double ImpliedInflationPct);

public sealed record MacroHistoryPoint(
    string Week,
    double Ipca2026,
    double Ipca2027,
    double Selic2026,
    double Selic2027,
    double Pib2026,
    double Pib2027,
    double Cambio2026,
    double Cambio2027);

public sealed record MacroSnapshotPayload(
    string Source,
    string UpdatedAt,
    string ReferenceDate,
    MacroCurrentRates CurrentRates,
    List<FocusExpectationRow> Focus,
    List<YieldCurvePoint> YieldCurves,
    List<MacroHistoryPoint> History8w);

public sealed record TreasuryBondItem(
    string Id,
    string Name,
    string Category,
    string MaturityDate,
    string AnnualRateLabel,
    double AnnualRatePct,
    double UnitPriceBrl,
    double MinInvestmentBrl,
    string Liquidity,
    string Indexer);

public sealed record TreasurySnapshotPayload(
    string Source,
    string UpdatedAt,
    List<TreasuryBondItem> Bonds);

public sealed record InvestorFlowTotals(
    double ForeignMn,
    double InstitutionalMn,
    double IndividualMn,
    double OthersMn);

public sealed record InvestorFlowPoint(
    string Date,
    double ForeignMn,
    double InstitutionalMn,
    double IndividualMn,
    double OthersMn);

public sealed record InvestorFlowPayload(
    string Source,
    string Range,
    string UpdatedAt,
    InvestorFlowTotals TotalsMn,
    List<InvestorFlowPoint> Series);

public sealed record CvmRatios(
    double? RoePct,
    double? RoicPct,
    double? NetMarginPct,
    double? EbitdaMarginPct,
    double? NetDebtToEbitda,
    double? CurrentLiquidity,
    double? CagrRevenue5yPct,
    double? CagrNetIncome5yPct);

public sealed record CvmIncomeRow(
    int Year,
    string Period,
    double RevenueBn,
    double? GrossProfitBn,
    double? EbitdaBn,
    double? EbitBn,
    double NetIncomeBn,
    double NetMarginPct);

public sealed record CvmBalanceRow(
    int Year,
    double TotalAssetsBn,
    double CashAndEquivalentsBn,
    double GrossDebtBn,
    double NetDebtBn,
    double EquityBn);

public sealed record CvmCashFlowRow(
    int Year,
    double OperatingCfBn,
    double InvestingCfBn,
    double FinancingCfBn,
    double FreeCashFlowBn);

public sealed record CvmDocumentItem(
    string Id,
    string Date,
    string Category,
    string Title,
    string? Url);

public sealed record CvmFinancialsPayload(
    string Ticker,
    string CompanyName,
    int? CvmCode,
    string Source,
    string UpdatedAt,
    CvmRatios Ratios,
    List<CvmIncomeRow> Incomes,
    List<CvmBalanceRow> Balances,
    List<CvmCashFlowRow> CashFlows,
    List<CvmDocumentItem> Documents);


