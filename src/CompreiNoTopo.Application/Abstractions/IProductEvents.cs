using CompreiNoTopo.Application.Analytics;

namespace CompreiNoTopo.Application.Abstractions;

/// The measurement of the product. It counts and times, and is never what an operation depends on.
public interface IProductEvents
{
    /// Never throws. Returns within two seconds, sent or not.
    Task SendAsync(ProductEvent productEvent, CancellationToken ct);
}
