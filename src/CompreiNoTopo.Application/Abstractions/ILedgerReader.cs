using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.Abstractions;

/// <summary>Reads only the authenticated owner's book.</summary>
public interface ILedgerReader
{
    Task<PortfolioSnapshot> ReadPortfolioAsync(string ownerId, CancellationToken ct);
}

public interface ITransactionPageReader
{
    Task<LedgerPage?> ReadPageAsync(string ownerId, DateOnly today, LedgerFilter filter, string? cursor, CancellationToken ct);
}

public interface IMarketEvidenceReader
{
    Task<ConsolidationMarketContext> ReadMarketAsync(PortfolioSnapshot data, CancellationToken ct);
}
