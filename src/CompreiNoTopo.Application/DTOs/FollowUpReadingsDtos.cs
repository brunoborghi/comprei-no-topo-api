using System.Text.Json.Serialization;

namespace CompreiNoTopo.Application.DTOs;

// The rules of FundamentalsReadingsDtos hold here: percentage points, absent is null, dates in yyyy-MM-dd and instants in ISO 8601.
// Reasons says what is missing in a reading that has the rest.

// News

public static class NewsEventTypes
{
    public static readonly IReadOnlyList<string> All = ["earnings", "dividends", "guidance", "mna", "financing", "buyback", "rating", "analyst",
        "management", "legal_regulatory", "operations", "market_move", "macro", "other"];
}

/// Without a filter MinImportance is null and EventTypes is empty.
public sealed record NewsQuery(string[] Tickers, DateOnly? From, DateOnly? To, int FeedVersion, int? MinImportance, IReadOnlyList<string> EventTypes,
    int? Page, int? Limit);

/// Label is positive, negative, neutral or mixed. Score goes from -1 to 1.
public sealed record NewsSentiment(string Label, double? Score);

public sealed record NewsSource(string Name, string? Url, string? PublishedAt);

/// The body of a 400. Accepted is what the parameter takes.
public sealed record NewsRefusal(string Error, string Parameter, IReadOnlyList<string> Accepted);

// Who owns a company and what its administrators bought and sold

public sealed record OwnershipReading(string Ticker, string? CompanyName, string Source, string FetchedAt, IReadOnlyList<string> Reasons,
    InsiderActivity? Insiders, OwnershipStructure? Shareholders);

/// The last 24 months.
public sealed record InsiderActivity(string? LatestReportDate, IReadOnlyList<InsiderMonth> Months);

/// Month is yyyy-MM. Direction is credit (bought) or debit (sold).
public sealed record InsiderMonth(string Month, string RoleGroup, string Direction, double? Quantity, double? VolumeBrl);

/// Up to fifteen holders, the largest first.
public sealed record OwnershipStructure(string? ReferenceDate, double? FreeFloatPct, IReadOnlyList<OwnershipHolder> Holders, OwnershipCounts? HolderCounts);

public sealed record OwnershipHolder(string Name, string? Kind, bool? IsController, double? TotalPct, double? CommonPct, double? PreferredPct);

public sealed record OwnershipCounts(long? Individuals, long? Companies, long? Institutions);

// Options

public sealed record OptionsReading(string Ticker, string? ReferenceDate, double? UnderlyingPrice, string Source, string FetchedAt,
    IReadOnlyList<string> Reasons, IReadOnlyList<string> Expirations, OptionVolatilityRank? IvRank);

/// IvRank and IvPercentile go from 0 to 100.
public sealed record OptionVolatilityRank(string? Date, double? IvPct, double? IvRank, double? IvPercentile, int? WindowDays);

public sealed record OptionChainReading(string Ticker, string Expiration, string? ReferenceDate, double? UnderlyingPrice, string Source, string FetchedAt,
    IReadOnlyList<string> Reasons, IReadOnlyList<OptionSeries> Series);

/// Side is call or put and Style is american or european. Theta is for a year and Vega for 1.00 of volatility.
public sealed record OptionSeries(string Symbol, string Side, string? Style, double? Strike, double? Close, double? Bid, double? Ask, double? Trades,
    double? Volume, double? OpenInterest, double? ImpliedVolatilityPct, double? Delta, double? Gamma, double? Theta, double? Vega);

// Alerts

/// Fired is how many notices were saved. Failed is how many pushes were not delivered, whose notices stay, and how many alerts could not be
/// saved, which wait for the next run. A device the service said no longer exists is forgotten and is in neither.
/// Considered is how many active alerts there were, and Reason comes only when none of them was evaluated.
public sealed record AlertsEvaluation(int Evaluated, int Fired, int Pushed, int Failed)
{
    public const string NoActiveAlerts = "no_active_alerts", NoSession = "no_session", MarketClosed = "market_closed", IncomesAfterClose = "incomes_after_close";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Considered { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    /// Prices wait for the market to open, and incomes for it to close.
    public static string Nothing(int considered, bool prices, bool session) =>
        considered == 0 ? NoActiveAlerts : !session ? NoSession : prices ? MarketClosed : IncomesAfterClose;
}

/// Only public market data: never a balance, a quantity, a result or a name.
/// Ticker and NoticeId tell the app where a touch leads.
public sealed record PushMessage(string Title, string Body, string AlertId, string? Ticker = null, string? NoticeId = null);

/// InvalidTokens are the ones the service said no longer exist.
public sealed record PushResult(int Sent, IReadOnlyList<string> InvalidTokens);
