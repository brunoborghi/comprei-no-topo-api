using CompreiNoTopo.Application.UseCases.Market;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The rows of every batch that answered. Failed has the symbols of the batches that did not,
/// which is not the same as a symbol the provider answered without.
public sealed record BrapiBatch<T>(IReadOnlyList<T> Rows, IReadOnlyList<string> Failed);

public static class BrapiBatcher
{
    private const int PlanSize = 20;

    public static int Size => Math.Max(1, BrapiBudget.Limit(Environment.GetEnvironmentVariable("BRAPI_BATCH_SIZE"), PlanSize));

    /// Every symbol once, in the order given, as the provider writes it.
    public static IReadOnlyList<string[]> Split(IEnumerable<string> symbols, int? size = null) =>
        [.. symbols.Select(BrapiSymbols.ToBrapi).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).Chunk(Math.Max(1, size ?? Size))];

    /// The batches leave together: the budget holds how many are in flight.
    public static async Task<BrapiBatch<T>> RunAsync<T>(IEnumerable<string> symbols,
        Func<string[], Task<BrapiReply<IReadOnlyList<T>>>> ask, int? size = null)
    {
        var batches = Split(symbols, size);
        var replies = await Task.WhenAll(batches.Select(ask));
        return new([.. replies.SelectMany(r => r.Value ?? [])],
            [.. batches.Where((_, i) => !replies[i].Answered).SelectMany(b => b)]);
    }
}
