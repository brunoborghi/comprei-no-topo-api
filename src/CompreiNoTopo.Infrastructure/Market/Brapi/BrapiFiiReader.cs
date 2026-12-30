using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// One real estate fund. Not filled yet: it asks nobody.
public sealed class BrapiFiiReader : IRealEstateFundReader
{
    public Task<SourceReading<FiiReading>> ReadAsync(string ticker, CancellationToken ct) =>
        Task.FromResult(new SourceReading<FiiReading>(ReadingReasons.NotAvailable));
}
