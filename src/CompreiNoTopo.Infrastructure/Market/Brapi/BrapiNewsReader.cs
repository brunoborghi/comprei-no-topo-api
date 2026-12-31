using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The news as items of the feed. Not filled yet: it asks nobody.
public sealed class BrapiNewsReader
{
    /// Null when the source did not answer, which is not the same as no news.
    public Task<IReadOnlyList<NewsItemDto>?> ReadAsync(IReadOnlyList<string> tickers, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NewsItemDto>?>(null);
}
