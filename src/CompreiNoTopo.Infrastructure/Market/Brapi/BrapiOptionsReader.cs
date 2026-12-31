using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The options of an asset. Not filled yet: it asks nobody.
public sealed class BrapiOptionsReader : IOptionsReader
{
    public Task<SourceReading<OptionsReading>> ReadAsync(string ticker, CancellationToken ct) =>
        Task.FromResult(new SourceReading<OptionsReading>(ReadingReasons.NotAvailable));

    public Task<SourceReading<OptionChainReading>> ReadChainAsync(string ticker, DateOnly expiration, string? side, CancellationToken ct) =>
        Task.FromResult(new SourceReading<OptionChainReading>(ReadingReasons.NotAvailable));
}
