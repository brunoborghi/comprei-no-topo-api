using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The stocks and funds that fit a filter. Not filled yet: it asks nobody.
public sealed class BrapiScreenerReader : IScreenerReader
{
    public Task<SourceReading<ScreenerReading>> ReadAsync(ScreenerQuery query, CancellationToken ct) =>
        Task.FromResult(new SourceReading<ScreenerReading>(ReadingReasons.NotAvailable));
}
