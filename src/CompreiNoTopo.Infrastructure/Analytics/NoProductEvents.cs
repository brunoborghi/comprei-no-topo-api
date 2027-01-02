using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Analytics;

namespace CompreiNoTopo.Infrastructure.Analytics;

/// Where the measurement is not configured: development, tests and CI.
public sealed class NoProductEvents : IProductEvents
{
    public static readonly NoProductEvents Instance = new();
    public Task SendAsync(ProductEvent productEvent, CancellationToken ct) => Task.CompletedTask;
}
