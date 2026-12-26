using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Tests;

internal static class TestConsolidation
{
    internal static readonly ConsolidationTime Time = new(
        new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero), new DateOnly(2026, 12, 26));
}
