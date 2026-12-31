using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

/// Nothing counts the use of the models yet, so no day has a count.
public sealed class FirestoreAiUsage : IAiUsageReader
{
    public Task<IReadOnlyList<AiUsageDay>> ReadAsync(int days, CancellationToken ct) => Task.FromResult<IReadOnlyList<AiUsageDay>>([]);
}
