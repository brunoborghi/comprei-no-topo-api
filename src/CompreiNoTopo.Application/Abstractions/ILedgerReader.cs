using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.Abstractions;

/// <summary>Reads only the authenticated owner's book and its related market evidence.</summary>
public interface ILedgerReader
{
    Task<PortfolioSnapshot> ReadPortfolioAsync(string ownerId, CancellationToken ct);
    Task<ConsolidationMarketContext> ReadMarketAsync(PortfolioSnapshot data, CancellationToken ct);
}
