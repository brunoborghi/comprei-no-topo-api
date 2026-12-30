using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// What a fund holds. Not filled yet: it asks nobody.
public sealed class BrapiHoldingsReader : IFundHoldingsReader
{
    public Task<FundComposition?> ReadAsync(string symbol, CancellationToken ct) => Task.FromResult<FundComposition?>(null);
}
