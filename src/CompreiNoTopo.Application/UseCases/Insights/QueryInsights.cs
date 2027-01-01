using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Insights;

public sealed class QueryAiBudget(IAiBudget budget)
{
    public Task<AiBudgetResponse> ExecuteAsync(string uid, CancellationToken ct) => budget.ReadAsync(uid, ct);
}

public sealed class ReadLetters(IInsightStore store)
{
    /// Half a year of weeks. The store keeps no more than this.
    public const int Kept = 26;

    public async Task<LettersResponse> ExecuteAsync(string uid, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return new(await store.ReadLettersAsync(uid, Math.Min(limit, Kept), ct));
    }
}
