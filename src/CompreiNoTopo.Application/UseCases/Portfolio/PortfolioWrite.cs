using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

internal static class PortfolioWrite
{
    // Recovery must also work after the original transaction was removed, or the portfolio was reset.
    public static async Task<PortfolioSnapshot> ReadBasisAsync(IPortfolioReader reader, IOperationReceipts receipts,
        string uid, PortfolioAttempt? attempt, string action, object payload, CancellationToken ct)
    {
        if (attempt != null)
        {
            if (attempt != PortfolioAttempt.Create(attempt.Id, action, payload, attempt.ExpectedRevision))
                throw new PortfolioConflictException("O comando não corresponde à intenção informada.");
            attempt.Check(await receipts.FindOperationAsync(uid, attempt.Id, ct));
        }

        var basis = (await reader.ReadCompleteAsync(uid, ct)).RequireComplete(uid);
        if (attempt != null && attempt.ExpectedRevision != basis.Coverage!.Revision)
        {
            // A concurrent request may have committed after our first lookup.
            attempt.Check(await receipts.FindOperationAsync(uid, attempt.Id, ct));
            if (attempt.ExpectedRevision.HasValue)
                throw new PortfolioConflictException("Revisão desatualizada. Atualize a carteira.");
        }
        return basis;
    }
}
