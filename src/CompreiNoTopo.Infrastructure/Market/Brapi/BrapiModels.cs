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

/// RequestedSymbol is the one asked; Symbol is the one the data is about, different when the ticker was renamed.
public sealed record BrapiRow<T>(string RequestedSymbol, string Symbol, bool Changed, T? Data);

public sealed record BrapiQuote(string? ShortName, string? LongName, string? Currency, double? RegularMarketPrice,
    double? RegularMarketChangePercent, double? RegularMarketPreviousClose, DateTimeOffset? RegularMarketTime,
    double? RegularMarketDayHigh, double? RegularMarketDayLow, double? RegularMarketVolume, double? MarketCap,
    double? FiftyTwoWeekLow, double? FiftyTwoWeekHigh);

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
public sealed record BrapiCoverage(string RequestedSymbol, string Symbol, string? Status, string? AssetType, string? SubType);

public sealed record BrapiProfile(string? Name, string? Sector, BrapiSector? B3Classification, string? LogoUrl);

/// DividendYield is a fraction of one.
public sealed record BrapiStatistics(double? TrailingPE, double? PriceToBook, double? EarningsPerShare, double? BookValue,
    double? MarketCap, double? DividendYield);

/// ReturnOnEquity is a fraction of one.
public sealed record BrapiFinancialData(double? ReturnOnEquity);

/// Type is national_holiday, exchange_holiday or partial_session.
public sealed record BrapiHoliday(string Date, string? Name, string? Type, string? SessionStart);

public sealed record BrapiMarketStatus(string? Date, bool? IsTradingDay, bool? IsOpen, string? Phase,
    DateTimeOffset? NextOpen, DateTimeOffset? NextClose);

/// The rates mean different things for each indexer: a spread over Selic, a nominal rate or a real one.
public sealed record BrapiTreasury(string Symbol, string? BondType, string? Indexer, string? CouponType, string? MaturityDate,
    string? BaseDate, double? BuyRate, double? SellRate, double? BuyPrice, double? SellPrice, double? BasePrice);

public sealed record BrapiAccountUsage(long? PlanLimit, long? CurrentUsage, long? RemainingUsage);
