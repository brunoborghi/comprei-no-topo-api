using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Market;
using System.Text.Json.Serialization;

namespace CompreiNoTopo.Api.Contracts;

public sealed record BenchmarkResponse(IndexHistory[] Indices);
// O v1 tem duas representações. Não emitir campos do provedor nacional na resposta internacional.
[JsonDerivedType(typeof(OfficialFundamentalsResponse))]
[JsonDerivedType(typeof(ConsolidatedFundamentalsResponse))]
public abstract record TickerFundamentalsResponse(string Ticker, string Source, string AssetClass,
    string? Name, DateTimeOffset CollectedAt, bool Stale, OfficialIndicators? Official);

public sealed record OfficialFundamentalsResponse : TickerFundamentalsResponse
{
    public Dictionary<string, double?> Fundamentals { get; }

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
    public Dictionary<string, IndicatorCheck> Checks { get; }
    public MarketReading[] Sources { get; }
    public string[] Unavailable { get; }
    public FundamentusRow Fundamentals { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FinancialVacancy? FinancialVacancy { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IndicatorOrigin? DividendYieldOrigin { get; }

    public ConsolidatedFundamentalsResponse(string ticker, ConsolidatedMarket item, DateTimeOffset now)
        : base(ticker, item.Origin,
            item.AssetClass, item.Name, item.CollectedAt, item.CollectedAt.AddDays(1) <= now, item.Official)
    {
        LegalName = item.LegalName;
        Cnpj = item.Cnpj;
        IdentityStatus = item.IdentityStatus;
        Checks = item.Checks;
        Sources = item.Sources;
        Unavailable = item.Unavailable;
        Fundamentals = item.Data;
        FinancialVacancy = item.FinancialVacancy;
        DividendYieldOrigin = item.DividendYieldOrigin;
    }
}

public static class FinancialResponseMetadata
{
    public static RouteHandlerBuilder ProducesPortfolioFundamentals(this RouteHandlerBuilder route) =>
        route.Produces<IReadOnlyList<OfficialIndicators>>();
}
