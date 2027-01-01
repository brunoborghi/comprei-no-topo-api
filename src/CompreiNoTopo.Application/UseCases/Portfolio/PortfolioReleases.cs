using System.Globalization;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record ReleaseVersions(string? Dividends = null, string? Instruments = null,
    string? Prices = null, string? Months = null, string? Equities = null,
    string? Daily = null, string? Private = null);

/// The source owns location selection. Only the configured artifacts may be opened.
public interface IPortfolioReleaseSource
{
    ReleaseVersions Versions { get; }
    byte[] ReadDividends();
    byte[] ReadInstruments();
    byte[] ReadPrices();
    byte[] ReadMonths();
    byte[] ReadEquities();
    byte[] ReadPrivate();
    Stream OpenDaily();
}

/// A single version set per host. Missing optional releases retain the legacy path.
/// A configured but invalid artifact must fail, never silently downgrade to missing.
public sealed class PortfolioReleases
{
    public static PortfolioReleases Empty { get; } = new();
    public ReleaseVersions Versions { get; } = new();
    private readonly Lazy<ILookup<string, Disclosure>?> dividends;
    private readonly Lazy<InstrumentRelease?> instruments;
    private readonly Lazy<Dictionary<(string, string), double>?> prices;
    private readonly Lazy<IReadOnlyDictionary<(string, string), CorroboratedMonth>?> months;
    private readonly Lazy<EquityRelease?> equities;
    private readonly Lazy<Dictionary<(string, DateOnly), decimal>?> daily;
    private readonly Lazy<TwrPrivateRelease?> personal;

    private PortfolioReleases()
    {
        dividends = new(() => null);
        instruments = new(() => null);
        prices = new(() => null);
        months = new(() => null);
        equities = new(() => null);
        daily = new(() => null);
        personal = new(() => null);
    }

    public PortfolioReleases(IPortfolioReleaseSource source)
    {
        Versions = source.Versions;
        dividends = new(() => Versions.Dividends is { } hash
            ? DividendArchive.Parse(source.ReadDividends(), hash)
                .ToLookup(x => x.Ticker, StringComparer.OrdinalIgnoreCase) : null);
        instruments = new(() => Versions.Instruments is { } hash
            ? InstrumentRelease.Parse(source.ReadInstruments(), hash, Parent(Versions.Dividends)) : null);
        prices = new(() => Versions.Prices is { } hash
            ? ReturnPriceRelease.Parse(source.ReadPrices(), hash, InstrumentParent()) : null);
        equities = new(() => Versions.Equities is { } hash
            ? EquityRelease.Parse(source.ReadEquities(), hash, Parent(Versions.Months), RequiredArchive().Through) : null);
        months = new(() => Versions.Months is { } hash
            ? MonthlyRelease.Parse(source.ReadMonths(), hash, Parent(Versions.Instruments), RequiredArchive(), Equities) : null);
        daily = new(() =>
        {
            if (Versions.Daily is not { } hash) return null;
            using var stream = source.OpenDaily();
            return DailyPriceRelease.Parse(stream, hash);
        });
        personal = new(() => Versions.Private is { } hash
            ? TwrPrivateRelease.Parse(source.ReadPrivate(), hash) : null);
    }

    private static string Parent(string? version) => version ?? throw new InvalidDataException("Missing parent");
    private InstrumentRelease RequiredArchive() => Archive ?? throw new InvalidDataException("Missing instruments");
    private string InstrumentParent() => Archive != null ? Parent(Versions.Instruments)
        : throw new InvalidDataException("Missing instruments");

    public InstrumentRelease? Archive => instruments.Value;
    internal EquityRelease? Equities => equities.Value;
    internal TwrPrivateRelease? Personal => personal.Value;
    public bool HasDailyPrices => daily.Value != null;
    public bool Applies(string ticker) => dividends.Value?.Contains(ticker) == true;

    /// The archive has distributions of a ticker and its source has no event to confront them with.
    public const string Unconfirmed = "unconfirmed_distribution";

    /// The doubts receive the ticker only when its source had events to confront with the archive.
    public bool Supplement(string ticker, List<HistoricalDividendEvent> events, IDictionary<string, IReadOnlyList<IncomeDoubt>>? doubts = null)
    {
        var archive = dividends.Value;
        if (archive == null || !archive.Contains(ticker)) return false;
        var rows = archive[ticker].ToList();
        var answered = events.Count > 0;
        var unconfirmed = new List<IncomeDoubt>();
        foreach (var row in rows)
            if (DividendArchive.Reconcile(events, row, rows) is not ("confirmed" or "completed"))
                unconfirmed.Add(new(row.Record, row.Pay));
        if (answered && doubts != null) doubts[ticker] = unconfirmed;
        return true; // Evidence of events alone never certifies interval completeness.
    }

    public ConsolidationMarketContext Prices(ConsolidationMarketContext context) =>
        context with
        {
            SupplementalUsdCloses = prices.Value,
            EstimatedMonths = months.Value,
            DailyBrlPrices = context.DailyBrlPrices ?? daily.Value
        };

    public ConsolidationMarketContext Attach(IEnumerable<PortfolioTransaction> transactions, ConsolidationMarketContext context)
    {
        var updated = Prices(context) with { PaymentEvidence = Payments(transactions) };
        return updated.DailyBrlPrices is { Count: > 0 } && Personal is { } release
            ? release.Apply(transactions, updated) : updated;
    }

    /// The two sources of payment dates alone, for a read that builds the income book without prices.
    public ConsolidationMarketContext PaymentSources(IReadOnlyList<PortfolioTransaction> transactions, ConsolidationMarketContext context) =>
        context with
        {
            PaymentEvidence = Payments(transactions),
            InvestorPayments = Versions.Daily != null ? Personal?.Apply(transactions, new()).InvestorPayments : null
        };

    // An amortization is principal and an unconfirmed identity may be another paper. Neither dates income.
    // A quantity under review does not matter: the book computes its own.
    private PaymentEvidence[]? Payments(IEnumerable<PortfolioTransaction> transactions) => Archive is not { } archive ? null :
        archive.Project(transactions.Where(t => DateOnly.TryParseExact(t.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _)), archive.Through)
            .Where(e => e.Kind != "Amortizacao" && e.Status is "estimated" or "position_review")
            .Select(e => new PaymentEvidence(e.Ticker, e.EligibilityDay, e.Pay, (double)e.Rate, e.Currency)).ToArray();

    /// The events already collected, when given, come first. The release alone answers only for the tickers without them.
    public ConsolidationMarketContext ForMutation(IEnumerable<PortfolioTransaction> transactions, ConsolidationMarketContext context,
        ConsolidationMarketContext? collected = null)
    {
        context = Attach(transactions, context);
        var map = new Dictionary<string, List<HistoricalDividendEvent>>(collected?.CorporateDividendsByTicker ??
            new Dictionary<string, List<HistoricalDividendEvent>>(), StringComparer.OrdinalIgnoreCase);
        var unavailable = new HashSet<string>(collected?.IncomeUnavailable ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
        var gaps = collected?.IncomeGaps?.ToDictionary(StringComparer.OrdinalIgnoreCase);
        foreach (var ticker in transactions.Select(x => x.Ticker?.Trim()).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var list = new List<HistoricalDividendEvent>();
            if (map.ContainsKey(ticker) || !Supplement(ticker, list)) continue;
            map[ticker] = list;
            unavailable.Add(ticker);
            if (gaps != null) gaps[ticker] = gaps.GetValueOrDefault(ticker) ?? Unconfirmed;
        }
        return map.Count == 0 && collected == null ? context : context with
        {
            CorporateDividendsByTicker = map,
            IncomeUnavailable = unavailable,
            IncomeDoubts = collected?.IncomeDoubts,
            IncomeGaps = gaps,
            IncomeOverrides = collected?.IncomeOverrides,
            MonthlyClosesByTicker = collected?.MonthlyClosesByTicker,
            CorporateSplitsByTicker = collected?.CorporateSplitsByTicker,
            SplitCoverageFrom = collected?.SplitCoverageFrom,
            SplitFeedFailed = collected?.SplitFeedFailed,
            SplitAdjustedCloses = collected?.SplitAdjustedCloses == true
        };
    }
}
