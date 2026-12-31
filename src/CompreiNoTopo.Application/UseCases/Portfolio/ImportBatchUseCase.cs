using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record ImportLine(int Position, string Decision, AddTransactionRequest Transaction);
public sealed record ImportBatch(int Version, int Total, int Index, long Revision, List<ImportLine> Rows);
public sealed record ImportReceipt(int Index, int Start, string Outcomes, int Imported, int Ignored,
    long Revision, string Digest, int Assets);
public sealed record ImportProgress(string Id, int Version, int Total, long Revision, List<ImportReceipt> Batches)
{
    public int Processed => Batches.Sum(b => b.Outcomes.Length);
    public int Confirmed => Batches.Sum(b => b.Imported);
    public int Ignored => Batches.Sum(b => b.Ignored);
    public int Remaining => Total - Processed;
}
public sealed record ImportPublication(ImportProgress Progress, int ExpectedIndex);

public sealed class ImportBatchUseCase(IPortfolioReader reader, IPortfolioCommitter committer,
    IImportProgress imports, ITreasuryPriceProvider? treasury = null,
    ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null, IMarketEvidenceReader? evidence = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<ImportReceipt> ExecuteAsync(string uid, string id, ImportBatch batch, CancellationToken ct)
    {
        if (!PortfolioAttempt.Valid(id) || batch.Version != 1 || batch.Total is < 1 or > 100000 ||
            batch.Index is < 0 or >= 250 || batch.Revision < 0 || batch.Rows is not { Count: > 0 and <= 400 } ||
            batch.Rows.Count != Math.Min(400, batch.Total - batch.Index * 400))
            throw new PortfolioConflictException("Manifesto, versão ou tamanho do lote inválido.");

        var progress = await imports.ReadImportAsync(uid, id, ct) ?? new(id, 1, batch.Total, batch.Revision, []);
        if (progress.Total != batch.Total || progress.Version != batch.Version || batch.Index > progress.Batches.Count)
            throw new PortfolioConflictException("Arquivo divergente ou lote fora de sequência.");
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(batch)));
        if (batch.Index < progress.Batches.Count)
        {
            var previous = progress.Batches[batch.Index];
            if (digest != previous.Digest)
                throw new PortfolioConflictException($"Lote {batch.Index + 1} já confirmado com outras linhas ou decisões.");
            return previous;
        }
        var basis = (await reader.ReadCompleteAsync(uid, ct)).RequireComplete(uid).RequireCurrent(_releases);
        if (progress.Revision != batch.Revision || basis.Coverage!.Revision != batch.Revision)
            throw new PortfolioConflictException("Revisão alterada. Atualize o extrato e revise as linhas restantes.");
        var external = basis.Transactions.Select(x => x.ExternalId).Where(x => !string.IsNullOrWhiteSpace(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existing = basis.Transactions.Select(PortfolioConsolidationEngine.BuildDeduplicationKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var additions = new List<PortfolioTransaction>();
        static PortfolioConflictException Rejected(int line, string message) =>
            new($"Linha {line} rejeitada. {message} Lote sem gravação.");
        var outcomes = new char[batch.Rows.Count];
        var time = ConsolidationContextHelper.Capture(clock);
        var now = time.Timestamp;
        var lines = new Dictionary<string, int>();
        for (int i = 0; i < batch.Rows.Count; i++)
        {
            int position = batch.Index * 400 + i + 1;
            var row = batch.Rows[i];
            if (row == null || row.Position != position || row.Transaction == null ||
                row.Decision is not ("include" or "ignore" or "distinct"))
                throw Rejected(position, "Posição ou decisão inválida.");
            if (row.Decision == "ignore") { outcomes[i] = 'I'; continue; }
            var x = row.Transaction;
            if (!DateOnly.TryParseExact(x.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                string.IsNullOrWhiteSpace(x.Type) || !AmortizationRule.Accepts(x.Type) ||
                string.IsNullOrWhiteSpace(x.AssetClass) || x.Currency is not ("BRL" or "USD") ||
                x.Quantity < 0 || x.UnitPrice < 0 || x.FeesBrl < 0 || x.TotalBrl < 0 ||
                (x.TotalBrl == 0 && x.Type is not ("Desdobramento" or "Grupamento" or "Bonificação")) ||
                (x.Type is "Compra" or "Venda" && (x.Quantity is not > 0 || string.IsNullOrWhiteSpace(x.Ticker))))
                throw Rejected(position, "Confira data, tipo, moeda, quantidade, valor e taxas.");
            var item = ImportPortfolioUseCase.Map(uid, x, now, $"imp_{Guid.NewGuid():N}");
            if (item.ExternalId != null && !external.Add(item.ExternalId))
                throw Rejected(position, "Identificador externo repetido. Ignore a repetição ou corrija a origem.");
            if (!existing.Add(PortfolioConsolidationEngine.BuildDeduplicationKey(item)) && row.Decision != "distinct")
                throw Rejected(position, "Possível duplicidade. Escolha importar como distinta ou ignorar.");
            additions.Add(item);
            lines[item.Id] = position;
            outcomes[i] = 'C';
        }

        if (AmortizationRule.Refused(basis, additions) is { } unpaid)
            throw Rejected(lines[unpaid.Id], AmortizationRule.Message);
        if (PlanQuoteBook.Refused(basis, additions) is { } unitized)
            throw new PortfolioConflictException($"{unitized} é mantido em cotas. Use o extrato do plano. Lote sem gravação.");
        var all = basis.Transactions.Concat(additions).ToList();
        var context = await ConsolidationContextHelper.ForMutationAsync(basis, all, time, treasury, evidence, _releases, ct);
        context = await TwrMarketRefresh.ExtendAtAsync(context, all, liveQuoteProvider, ct, time.Instant);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, all,
            basis.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase), context);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            all, assets, marketContext: context, previous: ConsolidationContextHelper.EligiblePrefix(basis, _releases))
            with
        { DividendRelease = _releases.Versions.Dividends };
        var receipt = new ImportReceipt(batch.Index, progress.Processed + 1, new string(outcomes), additions.Count,
            outcomes.Length - additions.Count, checked(batch.Revision + 1), digest, assets.Count);
        var updated = progress with { Revision = receipt.Revision, Batches = [.. progress.Batches, receipt] };
        await committer.CommitAsync(basis, additions, null, assets, summary, ct,
            publication: new ImportPublication(updated, batch.Index));
        return receipt;
    }
}
