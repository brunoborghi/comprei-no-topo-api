namespace CompreiNoTopo.Application.DTOs;

// Percentages are in percentage points and the money of a company or fund is in billions of reais.
// What the source leaves null stays null, never zero. Every date is yyyy-MM-dd and every instant is ISO 8601.

public enum StatementPeriod { Annual, Quarterly }

public static class ReadingReasons
{
    /// Nothing to show now: not collected yet, or the source did not answer.
    public const string NotAvailable = "not_available";
    /// The class of the asset does not have this data.
    public const string NotApplicable = "not_applicable";
    public const string NoProperties = "no_properties";
    public const string HoldingsUnavailable = "holdings_unavailable";
    /// The asset has no listed options.
    public const string NoOptions = "no_options";
}

/// The reading or, without one, the reason.
public sealed record SourceReading<T>(string? Reason) where T : class
{
    public T? Value { get; private init; }
    public static implicit operator SourceReading<T>(T value) => new((string?)null) { Value = value };
}

/// The body of a 404.
public sealed record ReadingUnavailable(string Reason, string Error);

// Real estate fund

/// Reasons says what is missing, as in no_properties. The properties are of the same filing as the vacancy.
public sealed record FiiReading(string Ticker, string? Name, string? Cnpj, string? SegmentType, string? Segment, string? ManagementType,
    string Source, string FetchedAt, IReadOnlyList<string> Reasons, FiiIndicators? Indicators, IReadOnlyList<FiiMonth> History,
    FiiVacancy? Vacancy, IReadOnlyList<FiiVacancyPoint> VacancyHistory, IReadOnlyList<FiiProperty> Properties, FiiAllocations? Allocations);

public sealed record FiiIndicators(string? AsOfDate, double? Price, double? NavPerShare, double? Pvp, double? DividendYield12mPct,
    double? DividendYield1mPct, double? TotalInvestors, double? EquityBn);

/// Oldest first, up to 60 months.
public sealed record FiiMonth(string ReferenceDate, double? Pvp, double? DividendYield12mPct, double? NavPerShare, double? TotalInvestors);

/// A fund with properties and no rate has this block with the rates null. Without properties the block is null.
public sealed record FiiVacancy(string ReferenceDate, double? VacancyPct, double? AverageVacancyPct, int PropertyCount, double? TotalAreaM2);

public sealed record FiiVacancyPoint(string ReferenceDate, double? VacancyPct);

/// By share of the revenue, up to 50.
public sealed record FiiProperty(string Name, string? PropertyClass, double? AreaM2, double? VacancyPct, double? DelinquencyPct, double? RevenueSharePct);

public sealed record FiiAllocations(string ReferenceDate, IReadOnlyList<FiiAllocation> Items);

public sealed record FiiAllocation(string AssetClass, double? ValueBn, double? SharePct);

// Screener

/// ListedFunds are the funds of B3 that are neither real estate ones nor ETFs. They have the indicators of the real estate funds.
public enum ScreenerMarket { Stocks, RealEstateFunds, ListedFunds }

/// Both ends are included.
public sealed record ScreenerRange(double? Min, double? Max);

/// A request already checked: every key is one of ScreenerIndicators, or a column when it is the order.
public sealed record ScreenerQuery(ScreenerMarket Market, string? Search, string? Sector, string SortBy, bool Descending, int Page, int Limit,
    IReadOnlyDictionary<string, ScreenerRange> Ranges);

public static class ScreenerIndicators
{
    public const int MaxLimit = 60, DefaultLimit = 20;
    public static IReadOnlyList<string> Stocks { get; } = ["pl", "pvp", "dividendYieldPct", "roePct", "netMarginPct", "ebitdaMarginPct",
        "netDebtToEbitda", "evEbitda", "revenueGrowthPct", "marketCapBn"];
    public static IReadOnlyList<string> RealEstateFunds { get; } = ["pvp", "dividendYieldPct", "lastDividend", "equityBn", "totalInvestors",
        "dailyTradedValueMn", "change12mPct"];
    /// Columns of the list that order it and do not filter it.
    public static IReadOnlyList<string> Columns { get; } = ["symbol", "name", "price", "changePct"];

    public static IReadOnlyList<string> Of(ScreenerMarket market) => market == ScreenerMarket.Stocks ? Stocks : RealEstateFunds;
    public static string DefaultSort(ScreenerMarket market) => market == ScreenerMarket.Stocks ? "marketCapBn" : "dailyTradedValueMn";
}

/// The body of a 400. Accepted is empty when the name is right and the value is not.
public sealed record ScreenerRefusal(string Error, string Parameter, IReadOnlyList<string> Accepted);

/// Metrics has every indicator of the market. One that is restricted is there as null.
public sealed record ScreenerItem(string Symbol, string Name, string AssetClass, string? Sector, double? Price, double? ChangePct,
    IReadOnlyDictionary<string, double?> Metrics);

public sealed record ScreenerReading(IReadOnlyList<ScreenerItem> Items, int TotalCount, int Page, bool HasMore, IReadOnlyList<string> Sectors,
    string Source, string FetchedAt);

// Exposure of the portfolio. Only percentages: no amount of the holder.

public sealed record ExposureReading(string AsOf, string FetchedAt, double? CoveragePct, string Source, IReadOnlyList<string> Reasons,
    IReadOnlyList<ExposureCompany> Companies, IReadOnlyList<ExposureSlice> Sectors, IReadOnlyList<ExposureSlice> Countries,
    IReadOnlyList<ExposureFund> Funds);

/// Symbol is null for a company without a code in the filing of the fund. Via has the code of each fund.
public sealed record ExposureCompany(string? Symbol, string Name, double WeightPct, double DirectPct, double IndirectPct, IReadOnlyList<string> Via);

public sealed record ExposureSlice(string Name, double WeightPct);

public sealed record ExposureFund(string Symbol, string? ReferenceDate, bool Covered);

/// What one fund holds, down to the last level the source opens. Public data: nothing in it is of a holder.
public sealed record FundComposition(string Symbol, string? ReferenceDate, IReadOnlyList<FundHolding> Holdings);

public sealed record FundHolding(string? Symbol, string? Name, string AssetClass, string? Country, string? Sector, double WeightPct);

// Comparison of the indicators of two sources

public sealed record FundamentalsComparison(IReadOnlyList<IndicatorComparison> Indicators)
{
    /// Of the last day it was counted. Null before the first.
    public IssuerOrigins? Identity { get; init; }
}

/// The shares in portfolios by where the CNPJ of the company came from, and the tickers in which brapi and a page differ.
public sealed record IssuerOrigins(int Pinned, int Official, int Brapi, int Page, int Missing, IReadOnlyList<string> Divergent);

public sealed record IndicatorComparison(string Indicator, int Compared, double? MedianDiffPct, IReadOnlyList<string> Above5Pct, string? Since, string? Until);
