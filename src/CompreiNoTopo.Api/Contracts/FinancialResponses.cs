using System.Text.Json.Serialization;
using CompreiNoTopo.Api.Extensions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Intelligence;

namespace CompreiNoTopo.Api.Contracts;

public sealed record BenchmarkResponse(IndexHistory[] Indices);
public sealed record FundamentalsSyncResponse(int Total, int Missing);
public sealed record StockPaymentResponse(string Ticker, string Date, double NetBrl);
public sealed record IncomeEvidenceResponse(
    string? Version, string Parent, DateOnly Through, InstrumentObservation[] Instruments,
    IEnumerable<InstrumentChange> Transitions, IEnumerable<string> Review,
    IncomeEvidence[] Evidence, long? Revision, TwrPrivateRelease.PaymentHistory? PaymentHistory,
    StockPaymentResponse[] StockPayments, IncomeContribution[] Contributions,
    IEnumerable<LiquidationBreakdown> Liquidations, string? ConfiguredPriceVersion,
    string? ConfiguredMonthVersion, string? EquityVersion, List<GrossMonth>? EstimatedGrossMonths)
{
    public bool ManagementOnly => true;
}

// O v1 tem duas representações. Não emitir campos do provedor nacional na resposta internacional.
[JsonDerivedType(typeof(OfficialFundamentalsResponse))]
[JsonDerivedType(typeof(ConsolidatedFundamentalsResponse))]
public abstract record TickerFundamentalsResponse(string Ticker, string Source, string AssetClass,
    string? Name, DateTimeOffset CollectedAt, bool Stale, OfficialIndicators? Official);

public sealed record OfficialFundamentalsResponse : TickerFundamentalsResponse
{
    public Dictionary<string,double?> Fundamentals { get; }

    public OfficialFundamentalsResponse(string ticker, OfficialIndicators report, DateTimeOffset now)
        : base(ticker, report.Source, report.AssetClass, report.Name, report.CollectedAt,
            report.CollectedAt.AddDays(1) <= now, report)
    {
        Fundamentals = report.Metrics.ToDictionary(x => x.Key, x => x.Value.Value);
    }
}

public sealed record ConsolidatedFundamentalsResponse : TickerFundamentalsResponse
{
    public string? LegalName { get; }
    public string? Cnpj { get; }
    public string IdentityStatus { get; }
    public Dictionary<string,IndicatorCheck> Checks { get; }
    public MarketReading[] Sources { get; }
    public string[] Unavailable { get; }
    public FundamentusRow Fundamentals { get; }

    public ConsolidatedFundamentalsResponse(string ticker, ConsolidatedMarket item, DateTimeOffset now)
        : base(ticker, item.Official?.Source ?? string.Join("+", item.Sources.Select(x => x.Source)),
            item.AssetClass, item.Name, item.CollectedAt, item.CollectedAt.AddDays(1) <= now, item.Official)
    {
        LegalName = item.LegalName;
        Cnpj = item.Cnpj;
        IdentityStatus = item.IdentityStatus;
        Checks = item.Checks;
        Sources = item.Sources;
        Unavailable = item.Unavailable;
        Fundamentals = item.Data;
    }
}

public static class FinancialResponseMetadata
{
    public static RouteHandlerBuilder ProducesPortfolioFundamentals(this RouteHandlerBuilder route) =>
        route.Produces<IReadOnlyList<OfficialIndicators>>();
}
