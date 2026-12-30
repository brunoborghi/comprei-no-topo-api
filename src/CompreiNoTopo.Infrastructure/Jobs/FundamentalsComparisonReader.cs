using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Jobs;

/// The differences each collection recorded between the two sources. None is recorded yet.
public sealed class FundamentalsComparisonReader : IFundamentalsComparisonReader
{
    public Task<SourceReading<FundamentalsComparison>> ReadAsync(CancellationToken ct) =>
        Task.FromResult(new SourceReading<FundamentalsComparison>(ReadingReasons.NotAvailable));
}
