using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Settings;

public sealed class QueryBrapiUsage(IBrapiUsageReader reader)
{
    /// Only today has a count for now, and it does not separate what each request was for.
    public async Task<BrapiUsageResponse> ExecuteAsync(int days, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        var usage = await reader.ReadUsageAsync(ct);
        var today = usage.Day is { } day
            ? new BrapiUsageDay(day, null, null, usage.Sent, usage.DailyLimit, null, usage.MonthRemaining, usage.MonthLimit) : null;
        return new(today is null ? [] : [today], today, usage.MonthRemaining, usage.MonthLimit, usage.MonthReset, "UTC");
    }
}

public sealed class QueryAiUsage(IAiUsageReader reader)
{
    public async Task<AiUsageResponse> ExecuteAsync(int days, CancellationToken ct) => new(await reader.ReadAsync(days, ct), "UTC");
}
