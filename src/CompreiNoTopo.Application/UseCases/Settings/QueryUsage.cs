using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Settings;

public sealed class QueryBrapiUsage(IBrapiUsageReader reader)
{
    public async Task<BrapiUsageResponse> ExecuteAsync(int days, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        var usage = await reader.ReadHistoryAsync(days, ct);
        return new(usage.Days, usage.Today, usage.Month?.Remaining, usage.Month?.Limit, usage.Month?.Reset?.UtcDateTime.ToString("O"), "UTC");
    }
}

public sealed class QueryAiUsage(IAiUsageReader reader)
{
    public async Task<AiUsageResponse> ExecuteAsync(int days, CancellationToken ct) => new(await reader.ReadAsync(days, ct), "UTC");
}
