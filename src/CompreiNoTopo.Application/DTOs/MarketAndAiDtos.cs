using System.Text.Json;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.DTOs;

public sealed record Observation(string Source, string Frequency, string? ReferenceDate, string CollectedAt,
    string State, string? PublishedAt = null, string? Revision = null);
public sealed record FocusWeek(string Date, double Median);
public sealed record MarketClock(string Source, string? TradedAt, string? TimeZone, string Session, string CollectedAt, double? PreviousClose, bool Operational);
public sealed record LiveQuoteEntry(
    string Ticker,
    double Price,
    double? ChangePct,
    string Currency,
    string Source,
    string UpdatedAt)
{
    public MarketClock? Clock { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<double>? Sparkline { get; init; }
}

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
    string FetchedAt)
{
    public MarketClock? Clock { get; init; }
    public double? SeriesChangePct { get; init; }
}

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
    double? MarketCap = null, string Source = "preset", MarketTrace? Trace = null);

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
    string Label, string? PublicEventId = null, string Installment = "1", int Revision = 1,
    DateOnly? Announcement = null, DateOnly? RecordDate = null)
{
    /// Identifiers this same event had before, in this source or in the one it took the place of. Kept out of the HTTP contract.
    [System.Text.Json.Serialization.JsonIgnore]
    public TextSet? Aliases { get; init; }

    /// What is known to be uncertain about the event, as one of EventMarks. Kept out of the HTTP contract.
    [System.Text.Json.Serialization.JsonIgnore]
    public TextSet? Marks { get; init; }
}

public static class EventMarks
{
    /// The amount is the one the provider gave, in a period where it could not be checked.
    public const string RawRateUnchecked = "raw_rate_unchecked";
    /// The payment date is the last day it may be paid, not the day it was.
    public const string PaymentDateDeadline = "payment_date_deadline";
}

/// A difference between a stored event that nothing may rewrite and the one brapi has. Reason is amount, payment,
/// only_stored or only_brapi. The amounts are per share.
public sealed record DividendDivergence(string ExDate, string Kind, string Reason, string? StoredSource, double? Stored, double? Brapi,
    string? StoredPayment, string? BrapiPayment);

public sealed record CorporateEventsCacheDocument(
    string Ticker,
    IReadOnlyList<ServerCorporateEvent> Events,
    string? UpdatedAt,
    string? ChosenSource,
    string? ChosenBy,
    string? ChosenAt, string? Revision = null, string? CoveredFrom = null)
{
    /// Collection state, kept out of the HTTP contract. Documents from before it have neither.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, SourceCollection>? Sources { get; init; }

    /// The last answer of brapi about dividends, dated by Sources["brapi"].AnsweredAt. An object
    /// without lists means it answered without that data, which is not the same as an empty list.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? BrapiDividends { get; init; }

    /// Version of the rule that restated the amounts of the whole history. None means it is not known.
    [System.Text.Json.Serialization.JsonIgnore]
    public int? Restatement { get; init; }

    /// What brapi says differently from the events that were settled. Null when they were never compared.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<DividendDivergence>? Divergences { get; init; }
}

/// When a source last answered and last failed for one ticker. Not asking changes neither.
/// Answer is what the source said at AnsweredAt, for the sources that keep it here.
public sealed record SourceCollection(string? AnsweredAt = null, string? FailedAt = null, string? Answer = null);

/// Requests sent to brapi with the key in one UTC day. Quotes is the part spent on prices, profiles and the index.
public sealed record BrapiSpend(DateOnly Day, int Sent, int Quotes)
{
    /// What the provider last said about the quota of the month. It outlives the day.
    public BrapiMonth? Month { get; init; }

    /// By use. Null in a day that also counted a request without saying what it was for.
    public BrapiUseCount? SentBy { get; init; }
    /// Requests that were ready to leave and the budget held back.
    public BrapiUseCount? RefusedBy { get; init; }
    /// The ceiling of the day when it was last counted.
    public int? Budget { get; init; }
    /// Of this day only, up to PausedUntil.
    public int? PausedSeconds { get; init; }
    public DateTimeOffset? PausedUntil { get; init; }

    /// The count with one more request, or null when the day has no room for it or the month is too far spent for this use.
    /// A stored day ahead of today comes from an instance with a faster clock: it does not go back.
    public static BrapiSpend? Next(BrapiSpend? stored, DateOnly today, bool quote, int daily, int quoteDaily,
        BrapiUse? use = null, BrapiMonth? seen = null, DateTimeOffset now = default)
    {
        var day = stored is not null && stored.Day >= today ? stored : new(today, 0, 0);
        var month = BrapiMonth.Latest(stored?.Month, seen);
        return day.Sent >= daily || quote && day.Quotes >= quoteDaily || use is { } asked && month?.Allows(asked, now) == false ? null
            : day with
            {
                Sent = day.Sent + 1,
                Quotes = day.Quotes + (quote ? 1 : 0),
                Month = month,
                SentBy = use is { } counted ? day.SentBy?.Add(counted) : null
            };
    }
}

/// What a request to brapi is for. Detail is everything the app can show later: funds, statements, options and news.
public enum BrapiUse { Quote, History, Events, Profile, Detail }

/// The quota of the month as one answer of the provider gave it, at the instant At.
public sealed record BrapiMonth(long Remaining, long Limit, DateTimeOffset At, DateTimeOffset? Reset = null)
{
    public static BrapiMonth? Latest(BrapiMonth? a, BrapiMonth? b) => a is null || b?.At > a.At ? b : a;

    /// Below a tenth of the month, details stop. Below three hundredths, only prices and dividends are left.
    /// After the renewal the count is not known, and nothing is refused for it.
    public bool Allows(BrapiUse use, DateTimeOffset now) => now >= Reset || use switch
    {
        BrapiUse.Quote or BrapiUse.Events => true,
        BrapiUse.Detail => Remaining * 10 >= Limit,
        _ => Remaining * 100 >= Limit * 3
    };
}

/// The use of the brapi key. Null means not known, never zero. PausedUntil is of the process that answers.
public sealed record BrapiUsage(bool Configured, string? Day, int? Sent, int DailyLimit, long? MonthRemaining, long? MonthLimit,
    string? MonthReset, string? PausedUntil);

/// Closes of one instrument by day, in the currency of the source. Without any close, the symbol is not priced.
public sealed record DailyCloses(string Symbol, string Currency, string Source, IReadOnlyDictionary<DateOnly, double> Closes)
{
    /// Restated for every later split and payment, so it changes backwards. Only the shares have it, and no balance uses it.
    public IReadOnlyDictionary<DateOnly, double>? Adjusted { get; init; }
}

/// Closes of B3 as they were traded, by ticker and day, for the quantity of that same day. Sessions is the calendar of the exchange.
public sealed record TradedCloses(IReadOnlyDictionary<string, IReadOnlyDictionary<DateOnly, double>> Raw,
    CompreiNoTopo.Domain.Services.TradingSessions Sessions);

/// CoveredFrom is the oldest start of a range the market feed answered for the ticker.
/// Failed lists the tickers whose feed did not answer in this read.
public sealed record CorporateEventsBatch(
    IReadOnlyDictionary<string, List<ServerCorporateEvent>> Events,
    IReadOnlyDictionary<string, DateOnly> CoveredFrom,
    IReadOnlySet<string> Failed)
{
    /// For each ticker, null when a source that can confirm its income answered about it, or why none did.
    public IReadOnlyDictionary<string, string?>? IncomeGaps { get; init; }
}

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
    string? Note = null, bool Truncated = false);

public sealed record DividendSourceDiagnosisPayload(
    string Ticker,
    IReadOnlyList<DividendSourceProbeResult> Sources,
    DividendSourceProbeResult Dump,
    CorporateEventsCacheDocument? Cache, string CacheStatus = "ok", int CacheElapsedMs = 0)
{
    /// How the stored history differs from brapi, as the last collection found it. Null when none compared them.
    public IReadOnlyList<DividendDivergence>? Divergences => Cache?.Divergences;
}

public sealed record DynamicAssetFundamentals(
    double? Pl,
    double? Pvp,
    double? Lpa,
    double? Vpa,
    double? ValorMercadoBi,
    double? LiquidezMediaM,
    double? RoePct,
    double? DividendYieldPct)
{
    public double? SessionVolumeUnits { get; init; }
}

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
    string FetchedAt)
{
    /// Only in a fund whose yield was completed by its own reading.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public UseCases.Market.IndicatorOrigin? DividendYieldOrigin { get; init; }
}

public sealed record NewsItemDto(
    string Id,
    string Title,
    string Publisher,
    string? Link,
    string? PublishedAt,
    string Category,
    List<string> RelatedTickers,
    string Source)
{
    public string? CanonicalUrl => Link;
    public string? Language { get; init; }
    public DateTimeOffset CollectedAt { get; init; } = DateTimeOffset.UtcNow;

    // Only in an item whose source has them.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? EventType { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NewsSentiment? Sentiment { get; init; }
    /// From 1 to 5.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Importance { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Summary { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? KeyPoints { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NewsSource>? Sources { get; init; }
    /// True when AI wrote the title and the summary.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Generated { get; init; }
}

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
    bool? ForceRefresh,
    // Resumo opcional da Travessia. Livre de tipo: um corpo malformado só deixa o boletim sem nota.
    JsonElement? Journey = null);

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

public sealed record MacroCurrentRates(
    double? SelicPct,
    double? CdiPct,
    double? Ipca12mPct,
    double? UsdBrl);

public sealed record FocusExpectationRow(
    string Id,
    string Indicator,
    string Unit,
    double? Y2026,
    double? Y2027,
    double? Y2028,
    double? Y2029,
    double? WeeklyDelta,
    string Trend4w)
{
    public Dictionary<int, List<FocusWeek>>? Weekly { get; init; }
    public Observation? Provenance { get; init; }
}

public sealed record YieldCurvePoint(
    int MaturityMonths,
    string Label,
    double PreRatePct,
    double? IpcaRealRatePct,
    double? ImpliedInflationPct)
{
    public Observation? Provenance { get; init; }
}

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
    List<MacroHistoryPoint> History8w)
{
    public Dictionary<string, Observation>? RateSources { get; init; }
    public List<int> FocusYears => Focus.SelectMany(x => x.Weekly?.Keys.AsEnumerable() ?? []).Distinct().Order().ToList();
}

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
    string Indexer)
{
    public string PriceKind { get; init; } = "reference";
    public Observation? Provenance { get; init; }
}

public sealed record TreasurySnapshotPayload(
    string Source,
    string UpdatedAt,
    List<TreasuryBondItem> Bonds)
{
    /// Why the list is empty: "source_unavailable" or "source_disabled". Absent when there are bonds.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
}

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
    List<InvestorFlowPoint> Series)
{
    public string Frequency { get; init; } = "unknown";
    public InvestorFlowTotals? PreviousTotalsMn { get; init; }
    public string? ReferenceDate { get; init; }
    public int SessionCount { get; init; }
    public bool Retained { get; init; }
    public bool Complete { get; init; }
}

public sealed record CvmRatios(
    double? RoePct,
    double? RoicPct,
    double? NetMarginPct,
    double? EbitdaMarginPct,
    double? NetDebtToEbitda,
    double? CurrentLiquidity,
    double? CagrRevenue5yPct,
    double? CagrNetIncome5yPct)
{
    /// End of the period the ratios are of.
    public string? AsOf { get; init; }
}

public sealed record CvmIncomeRow(
    int Year,
    string Period,
    double? RevenueBn,
    double? GrossProfitBn,
    double? EbitdaBn,
    double? EbitBn,
    double? NetIncomeBn,
    double? NetMarginPct)
{
    public string? EndDate { get; init; }
    /// First delivery to CVM. Null before 2011.
    public string? FilingDate { get; init; }
    public string? Consolidation { get; init; }
    public double? EpsBrl { get; init; }
}

public sealed record CvmBalanceRow(
    int Year,
    double? TotalAssetsBn,
    double? CashAndEquivalentsBn,
    double? GrossDebtBn,
    double? NetDebtBn,
    double? EquityBn)
{
    public string? EndDate { get; init; }
    public string? FilingDate { get; init; }
    public string? Consolidation { get; init; }
}

public sealed record CvmCashFlowRow(
    int Year,
    double? OperatingCfBn,
    double? InvestingCfBn,
    double? FinancingCfBn,
    double? FreeCashFlowBn)
{
    public string? EndDate { get; init; }
    public string? FilingDate { get; init; }
    public string? Consolidation { get; init; }
}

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
    List<CvmDocumentItem> Documents)
{
    public string? Method { get; init; }
    public int? FiscalYear { get; init; }
    public Dictionary<string, string>? Reasons { get; init; }
    public Dictionary<int, double?>? Revisions { get; init; }
    /// annual or quarterly. A quarter is isolated, not accumulated in the year.
    public string? Period { get; init; }
    public string? FetchedAt { get; init; }
    /// End of the latest period.
    public string? ReferenceDate { get; init; }
}


