using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Tests.Infrastructure;

// Frozen workloads can also select the pre-optimization query policy.
internal sealed class DailyBlocks(bool optimized = true) : DailyLedger(optimized)
{
    internal async Task SeedAsync(DocumentReference user, int count, Func<int, string> date, CancellationToken ct,
        Func<int, object>? createRow = null)
    {
        var blocks = Enumerable.Range(0, count).GroupBy(date).SelectMany(day => day.Chunk(Capacity));
        foreach (var batch in blocks.Chunk(250))
        {
            var pending = user.Database.StartBatch();
            foreach (var block in batch)
            {
                var rows = block.ToDictionary(n => $"t{n:D6}", n => createRow?.Invoke(n) ?? new
                {
                    ownerId = user.Id,
                    date = date(n),
                    type = "Compra",
                    ticker = "TEST3",
                    assetClass = "Ações BR",
                    quantity = 1,
                    unitPrice = 10,
                    totalBrl = 10
                });
                pending.Create(user.Collection("transactions").Document($"t{block[^1]:D6}"),
                    new { ownerId = user.Id, date = date(block[0]), rows });
            }
            await pending.CommitAsync(ct);
        }
    }
}
