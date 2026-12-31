using System.Text.Json.Serialization;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Api.Contracts;

/// O enriquecimento pertence à leitura HTTP e nunca ao snapshot persistido ou exportado.
public sealed record PortfolioReadResponse(
    string OwnerId,
    List<PortfolioAsset> Assets,
    List<PortfolioTransaction> Transactions,
    List<CustomProduct> CustomProducts,
    List<PriceAlert> PriceAlerts,
    List<CorporateEventOverride> CorporateEventOverrides,
    Dictionary<string, double> ClassTargets,
    string ExportedAt,
    PortfolioConsolidatedSummary? ConsolidatedSummary = null,
    PortfolioCoverage? Coverage = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ManagementComparison? ManagementComparison { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<LiquidityNotice>? LiquidityNotices { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SourceNotice>? SourceNotices { get; init; }
    public FireReference? Fire { get; init; }
    public RiskReport? Risk { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IncomeEvidenceResponse? IncomeEvidence { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IncomeEvidenceUnavailable { get; init; }

    public static PortfolioReadResponse From(PortfolioSnapshot book, IncomeEvidenceResponse? evidence) =>
        new(book.OwnerId, book.Assets, book.Transactions, book.CustomProducts, book.PriceAlerts,
            book.CorporateEventOverrides, book.ClassTargets, book.ExportedAt, book.ConsolidatedSummary, book.Coverage)
        {
            Fire = book.Fire,
            Risk = book.Risk,
            ManagementComparison = book.ManagementComparison,
            LiquidityNotices = book.LiquidityNotices,
            SourceNotices = book.SourceNotices,
            IncomeEvidence = evidence,
            IncomeEvidenceUnavailable = evidence is null ? true : null
        };
}
