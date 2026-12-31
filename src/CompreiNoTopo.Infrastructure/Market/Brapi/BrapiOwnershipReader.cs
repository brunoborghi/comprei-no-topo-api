using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The owners of a company and the trades of its administrators. Not filled yet: it asks nobody.
public sealed class BrapiOwnershipReader : IOwnershipReader
{
    public Task<SourceReading<OwnershipReading>> ReadAsync(string ticker, CancellationToken ct) =>
        Task.FromResult(new SourceReading<OwnershipReading>(ReadingReasons.NotAvailable));
}
