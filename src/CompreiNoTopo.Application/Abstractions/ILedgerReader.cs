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
    /// <summary>Only what the collection already stored: no source is asked. Events before the given day are left out.
    /// With the prices, it also brings the monthly closes and the splits, which cost one more read per ticker.</summary>
    Task<ConsolidationMarketContext> ReadMarketAsync(PortfolioSnapshot data, CancellationToken ct, DateOnly? since = null, bool prices = false);
}
