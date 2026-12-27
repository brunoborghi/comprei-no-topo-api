using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class ResetPortfolioUseCase(IPortfolioReader reader, IPortfolioRecovery recovery,
    PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<(bool Ok, string? Error, ResetPortfolioResult? Data)> ExecuteAsync(
        string uid,
        ResetPortfolioRequest req,
        CancellationToken ct, string? preview = null, long? expected = null)
    {
        if (!string.Equals(req.ConfirmPhrase?.Trim(), PortfolioConstants.ResetConfirmPhrase, StringComparison.Ordinal))
        {
            return (false, $"Confirmação inválida. Envie confirmPhrase exatamente igual a \"{PortfolioConstants.ResetConfirmPhrase}\".", null);
        }

        // Captura snapshot completo de backup ANTES de apagar qualquer coleção
        var backup = (await reader.ReadCompleteAsync(uid, ct)).RequireComplete(uid);
        if (preview == null || preview != backup.Coverage!.ResetPreview || expected != backup.Coverage.Revision)
            throw new PortfolioConflictException("Prévia ausente ou desatualizada. Atualize a carteira e confira a revisão.");
        var deletedCounts = await recovery.ResetPortfolioCollectionsAsync(backup.RequireCurrent(_releases), ct);

        return (true, null, new ResetPortfolioResult(
            Cleared: true,
            DeletedCounts: deletedCounts,
            Backup: backup,
            ResetAt: DateTimeOffset.UtcNow.ToString("O")));
    }
}
