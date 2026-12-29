using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using System.Text.Json.Serialization;

namespace CompreiNoTopo.Application.DTOs;

public sealed record AddTransactionRequest(
    string Date,
    string? Group,
    string Type,
    string? Ticker,
    string AssetClass,
    double? Quantity,
    double? UnitPrice,
    double TotalBrl,
    double? FeesBrl = 0,
    string? Status = "Confirmado",
    string? Notes = "",
    string? CustomProductId = null,
    YieldCurveConfig? YieldCurve = null,
    string? Currency = "BRL",
    string? ExternalId = null,
    double? EventFactor = null);

public sealed record AddTransactionResponse(
    PortfolioTransaction Transaction,
    int ConsolidatedAssetsCount,
    string UpdatedAt,
    OperationReceipt? Receipt = null);

/// <summary>Every editable field, always sent. A null quantity or price means the row has none.
/// A field that is missing, or that cannot change, is refused instead of ignored.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EditTransactionRequest(
    [property: JsonRequired] string Date,
    [property: JsonRequired] string Type,
    [property: JsonRequired] double? Quantity,
    [property: JsonRequired] double? UnitPrice,
    [property: JsonRequired] double TotalBrl,
    [property: JsonRequired] double FeesBrl,
    [property: JsonRequired] string Notes);

public sealed record EditTransactionIntent(string Id, EditTransactionRequest Changes);

public sealed record EditTransactionResponse(
    PortfolioTransaction Transaction,
    int ConsolidatedAssetsCount,
    string UpdatedAt,
    OperationReceipt? Receipt = null);

public sealed record DeleteTransactionResponse(
    string DeletedTransactionId,
    int RemainingAssetsCount,
    string UpdatedAt,
    OperationReceipt? Receipt = null);

public sealed record UpdateTargetsRequest(
    Dictionary<string, double> ClassTargets);

public sealed record ImportPortfolioRequest(
    List<AddTransactionRequest> Transactions);

public sealed record ImportPortfolioResult(
    int ImportedCount,
    int SkippedDuplicatesCount,
    int ConsolidatedAssetsCount,
    string ImportedAt,
    OperationReceipt? Receipt = null);

public sealed record PortfolioExportResult(
    string Format,
    string ContentType,
    string FileName,
    string Content);

public sealed record ResetStatus(string Id, long Revision, string Status, DateTimeOffset ExpiresAt,
    Dictionary<string, int> Counts, Dictionary<string, int> Progress);

public sealed record ResetPortfolioRequest(
    string? ConfirmPhrase);

public sealed record ResetPortfolioResult(
    bool Cleared,
    Dictionary<string, int> DeletedCounts,
    PortfolioSnapshot Backup,
    string ResetAt);

public sealed record UpsertCatalogEntryRequest(
    string Name,
    string AssetClass,
    string Sector,
    string Currency);

public sealed record UpdateAssetValuationRequest(
    double? ManualBalanceBrl = null,
    YieldCurveConfig? YieldCurve = null,
    string? Name = null,
    bool ClearManualBalance = false);

public sealed record ValuationIntent(string Ticker, UpdateAssetValuationRequest Changes,
    long? Restore, long? Expected, string? Maturity);

public sealed record ValuationResult(bool Ok, string? Error, PortfolioAsset? Asset, OperationReceipt? Receipt = null);

public sealed record ReconcilePortfolioResult(
    int ConsolidatedAssetsCount,
    int MonthlyHistoryPoints,
    double TotalBalanceBrl,
    double TotalInvestedBrl,
    string ReconciledAt,
    OperationReceipt? Receipt = null);
