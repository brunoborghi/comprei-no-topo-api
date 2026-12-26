using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.Abstractions;

/// <summary>Reads only the authenticated owner's book.</summary>
public interface ILedgerReader
{
    Task<PortfolioSnapshot> ReadPortfolioAsync(string ownerId, CancellationToken ct);
}

public interface IMarketEvidenceReader
{
    Task<ConsolidationMarketContext> ReadMarketAsync(PortfolioSnapshot data, CancellationToken ct);
}
