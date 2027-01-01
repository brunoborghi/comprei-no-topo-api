namespace CompreiNoTopo.Infrastructure.Market.Brapi;

// Only the fields that are read. A field the provider leaves null stays null: absent is not zero.
// Days come as the instant of midnight in Brasília, so they are kept as text and read by BrapiDay.

public enum BrapiOutcome
{
    /// The provider answered. A symbol it does not know is left out of the answer.
    Answered,
    /// Nothing left: no key, pause, ceiling or quota. It is not a failure of the source.
    NotSent,
    Failed
}

public sealed record BrapiReply<T>(BrapiOutcome Outcome, T? Value = default, int? Status = null)
{
    public bool Answered => Outcome == BrapiOutcome.Answered;
}

public static class BrapiDay
{
    public static DateOnly? Of(string? instant) => instant is { Length: >= 10 } && DateOnly.TryParseExact(instant[..10], "yyyy-MM-dd",
        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) ? day : null;
}

/// A number that comes as text. What cannot be read is absent, not zero.
public static class BrapiNumber
{
    public static decimal? Of(string? text) => decimal.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint,
        System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : null;
}

/// RequestedSymbol is the one asked; Symbol is the one the data is about, different when the ticker was renamed.
public sealed record BrapiRow<T>(string RequestedSymbol, string Symbol, bool Changed, T? Data);

public sealed record BrapiQuote(string? ShortName, string? LongName, string? Currency, double? RegularMarketPrice,
    double? RegularMarketChangePercent, double? RegularMarketPreviousClose, DateTimeOffset? RegularMarketTime,
    double? RegularMarketDayHigh, double? RegularMarketDayLow, double? RegularMarketVolume, double? MarketCap,
    double? FiftyTwoWeekLow, double? FiftyTwoWeekHigh)
{
    public double? RegularMarketOpen { get; init; }
}

public sealed record BrapiSeries(string? UsedInterval, string? UsedRange, IReadOnlyList<BrapiBar>? HistoricalDataPrice);

/// Date is in Unix seconds. The raw prices only come when asked for, in daily bars.
public sealed record BrapiBar(long Date, double? Open, double? High, double? Low, double? Close, double? Volume,
    double? AdjustedClose, double? RawOpen, double? RawHigh, double? RawLow, double? RawClose);

public sealed record BrapiDividends(IReadOnlyList<BrapiCashDividend>? CashDividends,
    IReadOnlyList<BrapiStockDividend>? StockDividends, IReadOnlyList<BrapiSubscription>? Subscriptions);

/// RawRate is the gross amount paid per share on the day. Rate is divided by the quantity events that came later.
public sealed record BrapiCashDividend(string? Label, double? Rate, double? RawRate, string? LastDatePrior, string? ExDate,
    string? PaymentDate, bool? PaymentDateIsDeadline, string? ApprovedOn, string? Remarks);

public sealed record BrapiStockDividend(string? Label, double? Factor, string? CompleteFactor, string? LastDatePrior,
    string? ExDate, string? ApprovedOn, string? Remarks);

public sealed record BrapiSubscription(string? Label, double? Percentage, double? PriceUnit, string? LastDatePrior,
    string? TradingPeriodStart, string? TradingPeriodEnd, string? SubscriptionDate, string? ApprovedOn);

/// The income of a fund, from the route of the real estate funds or from the one of the other listed funds.
public sealed record BrapiFundDividend(string Symbol, string? Label, double? Rate, double? RawRate, string? LastDatePrior,
    string? ExDate, string? PaymentDate, string? ApprovedOn, string? DeclaredDate, string? Remarks);

public sealed record BrapiSector(string? Sector, string? Subsector, string? Segment);

public sealed record BrapiTicker(string Symbol, string? Isin, string? Name, string? LongName, string? AssetType, string? SubType,
    string? Sector, BrapiSector? B3Classification, bool? IsActive, string? LogoUrl)
{
    public BrapiTickerQuote? Quote { get; init; }
}

public sealed record BrapiTickerQuote(double? LastPrice, double? ChangePercent, double? Volume, double? MarketCap);

public sealed record BrapiPagination(int Page, int Limit, int TotalItems, int TotalPages, bool HasNextPage);

public sealed record BrapiTickerPage(IReadOnlyList<BrapiTicker> Results, BrapiPagination? Pagination);

/// ConversionRatio is the new shares for each old one, null when the provider did not confirm it.
public sealed record BrapiRename(string OldSymbol, string NewSymbol, string CanonicalSymbol, string? EffectiveDate, double? ConversionRatio);

/// Status is available, renamed, unknown or wrong_endpoint.
public sealed record BrapiCoverage(string RequestedSymbol, string Symbol, string? Status, string? AssetType, string? SubType,
    BrapiAvailableData? AvailableData = null);

/// The income of the funds that are not real estate ones has no field here.
public sealed record BrapiAvailableData(bool? StockDividends, bool? FiiDividends);

public sealed record BrapiProfile(string? Name, string? Sector, BrapiSector? B3Classification, string? LogoUrl, string? Cnpj = null);

/// DividendYield is a fraction of one.
public sealed record BrapiStatistics(double? TrailingPE, double? PriceToBook, double? EarningsPerShare, double? BookValue,
    double? MarketCap, double? DividendYield, double? EnterpriseToEbitda);

/// Of the last twelve months. Returns and margins are fractions of one. A bank has no ReturnOnInvestedCapital and no debt ratio.
public sealed record BrapiFinancialData(string? EndDate, double? ReturnOnEquity, double? ReturnOnInvestedCapital, double? ProfitMargins,
    double? EbitdaMargins, double? NetDebtToEbitda, double? CurrentRatio);

// Statements, newest first, in reais. A quarter is isolated. FilingDate is null before 2011.

/// The company does not file the earnings per share of the last quarter alone: they are null there.
public sealed record BrapiIncomeStatement(string? Type, string? EndDate, string? FilingDate, string? ConsolidationType, double? TotalRevenue,
    double? GrossProfit, double? Ebit, double? CleanEbitda, double? NetIncome, double? NetIncomeApplicableToCommonShares,
    double? BasicEarningsPerCommonShare, double? BasicEarningsPerPreferredShare, double? BasicEarningsPerShare, double? EarningsPerShare);

/// ShareholdersEquity has the minority interest in it. TotalStockholderEquity was null in every row recorded.
/// The two loans already have the debentures and the leases in them.
public sealed record BrapiBalanceSheet(string? Type, string? EndDate, string? FilingDate, string? ConsolidationType, double? TotalAssets,
    double? Cash, double? ShortTermInvestments, double? LoansAndFinancing, double? LongTermLoansAndFinancing, double? ShareholdersEquity,
    double? ControllerShareholdersEquity, double? TotalStockholderEquity);

/// FreeCashFlow is the operating flow plus the one of investment.
public sealed record BrapiCashFlow(string? Type, string? EndDate, string? FilingDate, string? ConsolidationType, double? OperatingCashFlow,
    double? InvestmentCashFlow, double? FinancingCashFlow, double? FreeCashFlow);

// Real estate funds. Every rate and share is a fraction of one.

public sealed record BrapiFiiIndicators(string Symbol, string? Name, string? Cnpj, string? SegmentType, string? SegmentoAtuacao, string? TipoGestao,
    string? AsOfDate, double? Price, double? NavPerShare, double? PriceToNav, double? DividendYield12m, double? DividendYield1m,
    double? TotalInvestors, double? Equity);

public sealed record BrapiFiiMonth(string Symbol, string? ReferenceDate, double? Price, double? NavPerShare, double? PriceToNav,
    double? DividendYield12m, double? DividendYield1m, double? TotalInvestors, double? Equity);

public sealed record BrapiPropertySummary(double? Count, double? TotalArea, double? VacancyRate, double? AverageVacancyRate, double? PropertiesWithVacancy);

public sealed record BrapiProperty(string? Name, string? PropertyClass, double? Area, double? VacancyRate, double? DelinquencyRate,
    double? RevenueShare, bool? Confidential);

/// By share of the revenue, the largest first.
public sealed record BrapiFiiProperties(string? Symbol, string? ReferenceDate, BrapiPropertySummary? Summary, IReadOnlyList<BrapiProperty>? Properties);

public sealed record BrapiFiiPropertiesQuarter(string? Symbol, string? ReferenceDate, BrapiPropertySummary? Summary);

/// In reais. The properties of the fund come counted and without a value.
public sealed record BrapiFiiAllocation(string? AssetClass, double? Count, double? Value);

public sealed record BrapiFiiPortfolio(string? Symbol, string? ReferenceDate, IReadOnlyList<BrapiFiiAllocation>? Allocations);

// Screeners

/// One page of a screener. SortBy and the keys of Limits are the names of the provider, as in returnOnEquity and returnOnEquityMin,
/// and the limits are in its units: fractions, but for changePercent. Sector is part of the name of a sector,
/// or for a fund the exact name of its segment.
public sealed record BrapiScreen(string? Search, string? Sector, string SortBy, bool Descending, int Page, int Limit,
    IReadOnlyDictionary<string, double> Limits);

public sealed record BrapiScreenPage<T>(IReadOnlyList<T> Results, BrapiPagination Pagination);

public sealed record BrapiScreenedStock(string Symbol, string? Name, string? SubType, string? Sector, BrapiSector? B3Classification,
    BrapiTickerQuote? Quote, BrapiStockMetrics? Metrics);

public sealed record BrapiStockMetrics(double? TrailingPE, double? PriceToBook, double? EnterpriseToEbitda, double? EarningsPerShare,
    double? BookValuePerShare, double? NetMargin, double? DividendYield, double? ReturnOnEquity, double? EbitdaMargin,
    double? NetDebtToEbitda, double? RevenueGrowth);

public sealed record BrapiScreenedFund(string Symbol, string? Name, string? SubType, BrapiTickerQuote? Quote, BrapiFundRecord? Fund,
    BrapiFundMetrics? Metrics);

public sealed record BrapiFundRecord(string? Cnpj, string? Type, string? SegmentType, string? Segment);

public sealed record BrapiFundMetrics(double? AverageDailyTradedValue, double? DividendYield, double? LastDividend, double? NavPerShare,
    double? PriceToNav, double? Equity, double? TotalInvestors, double? PriceChange12m);

// Composition of a fund. The weights are in percentage points.

public sealed record BrapiFundComposition(string? Symbol, string? Name, string? AssetType, string? ReferenceDate, BrapiCompositionSummary? Summary,
    IReadOnlyList<BrapiHolding>? Holdings, BrapiPagination? Pagination);

/// ResolvedPercent is how much of the fund could be opened.
public sealed record BrapiCompositionSummary(double? HoldingsCount, double? ConfidentialWeightPercent, double? ResolvedPercent,
    IReadOnlyList<BrapiCompositionCountry>? Countries = null);

public sealed record BrapiCompositionCountry(string? Country, string? CountryName);

public sealed record BrapiHolding(string? Symbol, string? Name, string? AssetClass, string? Country, string? Sector, double? WeightPercent,
    BrapiHoldingNode? Node = null);

/// Only in a row that is itself a fund (localFund, foreignFund, etfBdr) or a single asset, as gold. A fund that was opened is not a row.
public sealed record BrapiHoldingNode(string? Kind);

// News. The title and the summary are written by the provider's AI out of the sources.

/// EventType is one of NewsEventTypes. Importance goes from 1 to 5. The instants are ISO 8601.
public sealed record BrapiNews(string Id, string? Title, string? Summary, IReadOnlyList<string>? KeyPoints, string? EventType, BrapiSentiment? Sentiment,
    int? Importance, IReadOnlyList<BrapiNewsAsset>? Assets, IReadOnlyList<BrapiNewsSource>? Sources, string? PublishedAt, string? UpdatedAt);

/// Score goes from -1 to 1.
public sealed record BrapiSentiment(string? Label, double? Score);

/// Tickers has every class of the company.
public sealed record BrapiNewsAsset(string? Ticker, IReadOnlyList<string>? Tickers, string? Name, string? Relevance);

public sealed record BrapiNewsSource(string? Name, string? Url, string? PublishedAt);

// Results calendar and owners

/// The count of pages of the newer routes.
public sealed record BrapiCount(int Page, int Limit, int Total, bool HasMore);

/// Status is scheduled, published or overdue, and DateStatus is confirmed or estimated. FiscalPeriod is FY, Q1, Q2 or Q3.
public sealed record BrapiEarnings(string Id, string? CompanyName, IReadOnlyList<string>? Tickers, int? FiscalYear, string? FiscalPeriod, string? PeriodEnd,
    string? Date, string? DateStatus, string? Status, string? PlannedDate, string? ReportedDate, string? CallDate,
    IReadOnlyList<System.Text.Json.JsonElement>? DateChanges);

public sealed record BrapiInsiders(string? CompanyName, string? DisclosureLevel, string? FirstReportDate, string? LatestReportDate,
    IReadOnlyList<BrapiInsiderTransaction>? Transactions, BrapiCount? Pagination);

/// The numbers are text, read by BrapiNumber. Direction is credit or debit, and MovementType says of what:
/// taking office (Posse) is a credit and leaving is a debit, so neither alone is a purchase or a sale.
public sealed record BrapiInsiderTransaction(string Id, string? ReportDate, string? TransactionDate, string? CompanyRelation, string? RoleGroup,
    string? Direction, string? MovementType, string? SecurityType, string? SecurityClass, string? UnitPrice, string? Volume, string? Quantity);

/// The percentages are in percentage points.
public sealed record BrapiShareholders(string? CompanyName, BrapiFiling? Filing, IReadOnlyList<BrapiShareholder>? Shareholders, BrapiStake? FreeFloat,
    BrapiHolderCounts? HolderCounts);

public sealed record BrapiFiling(string? ReferenceDate, string? FiledAt);

public sealed record BrapiShareholder(string? Kind, string? Name, bool? IsController, double? CommonPercent, double? PreferredPercent, double? TotalPercent);

public sealed record BrapiStake(double? CommonPercent, double? PreferredPercent, double? TotalPercent);

public sealed record BrapiHolderCounts(long? Individuals, long? Companies, long? Institutions);

// Options and futures. Volatility, rank and percentile are fractions of one.

public sealed record BrapiOptionExpirations(string? Underlying, IReadOnlyList<string>? Expirations);

public sealed record BrapiOptionChain(string? ExpirationDate, string? Date, IReadOnlyList<BrapiOptionSeries>? Series);

/// Only the series that traded. Bid and Ask are zero when there is no offer.
public sealed record BrapiOptionSeries(string Symbol, string? Side, string? OptionStyle, double? Strike, double? Close, double? Bid, double? Ask,
    double? Trades, double? Volume, double? OpenInterest);

public sealed record BrapiOptionAnalytics(string? ExpirationDate, string? Date, IReadOnlyList<BrapiOptionGreeks>? Analytics);

/// Theta is for a year and Vega for 1.00 of volatility. With a NullReason, as in iv_not_converged, all the five are null.
public sealed record BrapiOptionGreeks(string Symbol, string? Side, string? OptionStyle, double? Strike, double? UnderlyingPrice, double? OpenInterest,
    double? ImpliedVolatility, double? Delta, double? Gamma, double? Theta, double? Vega, string? NullReason);

/// Of the last 52 weeks. Reason says why there is no rank: not_available, no_data, insufficient_history or stale.
public sealed record BrapiIvRank(string? Underlying, string? Date, double? Iv, double? IvRank, double? IvPercentile, int? WindowDays, string? Reason);

public sealed record BrapiTermStructure(string? Asset, IReadOnlyList<BrapiFuture>? Contracts);

/// Date is in Unix seconds. SettlementRate is a percentage a year and only comes in a contract of interest (QuotationType rate).
public sealed record BrapiFuture(string Symbol, string? QuotationType, string? ExpirationDate, long? Date, double? Settlement, double? SettlementRate);

/// Type is national_holiday, exchange_holiday or partial_session.
public sealed record BrapiHoliday(string Date, string? Name, string? Type, string? SessionStart);

public sealed record BrapiMarketStatus(string? Date, bool? IsTradingDay, bool? IsOpen, string? Phase,
    DateTimeOffset? NextOpen, DateTimeOffset? NextClose);

public sealed record BrapiBondName(string Symbol);

/// The rates mean different things for each indexer: a spread over Selic, a nominal rate or a real one.
public sealed record BrapiTreasury(string Symbol, string? BondType, string? Indexer, string? CouponType, string? MaturityDate,
    string? BaseDate, double? BuyRate, double? SellRate, double? BuyPrice, double? SellPrice, double? BasePrice);

public sealed record BrapiAccountUsage(long? PlanLimit, long? CurrentUsage, long? RemainingUsage);
