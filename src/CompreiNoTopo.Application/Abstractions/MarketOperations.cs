using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using System.Text.Json;

namespace CompreiNoTopo.Application.Abstractions;

public sealed record IndexHistory(string Symbol, string Name, string Currency, IReadOnlyDictionary<string, decimal> ReturnsPct);

public interface IBenchmarkHistory
{
    Task<IndexHistory[]> AllAsync(CancellationToken ct);
    Task<RiskInputs> ForRiskAsync(RiskInputs? configured, CancellationToken ct);
}

public interface IPortfolioIndicators
{
    Task<IReadOnlyList<OfficialIndicators>> Portfolio(PortfolioSnapshot snapshot, CancellationToken ct);
}

/// Disabled has the scraped pages the settings turned off: absent by choice, and not a failure.
public sealed record FundamentalsSyncResponse(int Total, int Missing, IReadOnlyList<string> Disabled);
public sealed record SyncOfficialMarketDataRequest(
    List<string>? Tickers = null,
    List<int>? Years = null,
    bool SyncCotahist = true,
    bool SyncDividends = true,
    bool SyncPtax = true,
    bool? IncludePortfolioTickers = null,
    bool SyncCvmFii = true,
    bool SyncUsCloses = true);

public sealed record RoutineOutcome(JsonElement Body, int Status)
{
    public static RoutineOutcome Of(object data, int status = 200) => new(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web), status);
    public bool Completed => Status == 200 && Body.GetProperty("synced").GetBoolean();
}

public interface IMarketRoutines
{
    Task<RoutineOutcome> Flow(CancellationToken ct);
    Task<FundamentalsSyncResponse?> Fundamentals(CancellationToken ct);
    Task<RoutineOutcome> Official(SyncOfficialMarketDataRequest? body, CancellationToken ct);
}
