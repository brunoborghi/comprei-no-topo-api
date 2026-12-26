using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public interface IPortfolioAlerts
{
    Task<List<PriceAlert>> ReadAsync(string uid, CancellationToken ct);
}

public sealed class GetPortfolioUseCase(IPortfolioReader repository, IPortfolioAlerts? alerts = null,
    IPortfolioOverview? overview = null, TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<PortfolioSnapshot> ExecuteAsync(string uid, CancellationToken ct, bool includeAlerts = false,
        bool useProjection = false)
    {
        var snapshot = (useProjection && overview != null
            ? await overview.ReadOpeningAsync(uid, ct)
            : await repository.ReadCompleteAsync(uid, ct)).RequireComplete(uid);
        snapshot.RequireCurrent(_releases);
        if (includeAlerts && alerts is not null)
            snapshot = (snapshot with { PriceAlerts = await alerts.ReadAsync(uid, ct) }).RequireComplete(uid);
        if (snapshot.ConsolidatedSummary is null && snapshot.Transactions.Count > 0)
        {
            var time = ConsolidationContextHelper.Capture(clock);
            if (snapshot.Coverage!.Status == "legacy")
            {
                var existing = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
                snapshot = snapshot with
                {
                    Assets = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, snapshot.Transactions, existing)
                };
                snapshot = snapshot with { Coverage = snapshot.Coverage with { AssetCount = snapshot.Assets.Count } };
            }
            var computed = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
                snapshot.Transactions,
                snapshot.Assets);
            return snapshot with { ConsolidatedSummary = computed };
        }
        return snapshot;
    }
}

internal static class ConsolidationContextHelper
{
    internal static ConsolidationTime Capture(TimeProvider? clock)
    {
        var instant = (clock ?? TimeProvider.System).GetUtcNow();
        var local = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(instant, "America/Sao_Paulo");
        return new(instant, DateOnly.FromDateTime(local.DateTime));
    }

    // Link compares every monthly input. The first mismatch invalidates the whole suffix.
    internal static ReturnReport? EligiblePrefix(PortfolioSnapshot basis, PortfolioReleases releases) =>
        basis.Coverage is { Status: "current", Complete: true, Rejected: 0 } coverage &&
        coverage.ProjectionRevision == coverage.Revision &&
        basis.ConsolidatedSummary is { Returns: { QualityVersion: 1, Version: "returns.v1" } report } summary &&
        summary.DividendRelease == releases.Versions.Dividends ? report : null;

    public static async Task<ConsolidationMarketContext> BuildAsync(
        ITreasuryPriceProvider? provider,
        CancellationToken ct)
    {
        if (provider is null)
        {
            return new ConsolidationMarketContext();
        }

        var ratesTask = provider.GetReferenceRatesAsync(ct);
        var treasuryTask = provider.GetSecondaryMarketUnitPricesAsync(ct);
        var treasuryHistoryTask = provider.GetHistoricalMonthlyTreasuryPuAsync(ct);
        var dailyCdiTask = provider.GetHistoricalDailyCdiPctAsync(ct);
        var monthlyIpcaTask = provider.GetHistoricalMonthlyIpcaPctAsync(ct);
        var monthlyPtaxTask = provider.GetHistoricalMonthlyPtaxUsdBrlAsync(ct);
        await Task.WhenAll(ratesTask, treasuryTask, treasuryHistoryTask, dailyCdiTask, monthlyIpcaTask, monthlyPtaxTask);
        var (cdi, ipca) = ratesTask.Result;
        return new ConsolidationMarketContext(
            CdiAnnualPct: cdi,
            IpcaAnnualPct: ipca,
            TreasuryUnitPrices: treasuryTask.Result,
            HistoricalDailyCdiPct: dailyCdiTask.Result,
            HistoricalMonthlyIpcaPct: monthlyIpcaTask.Result,
            HistoricalMonthlyTreasuryPu: treasuryHistoryTask.Result,
            DailyPtaxSales: monthlyPtaxTask.Result.Count > 0 ? await provider.GetDailyPtaxSalesAsync(ct) : null,
            MonthlyUsdBrl: monthlyPtaxTask.Result is { Count: > 0 } ? monthlyPtaxTask.Result : null);
    }
}

public sealed class AddTransactionUseCase(
    IPortfolioReader reader, IPortfolioCommitter committer, IOperationReceipts receipts,
    ITreasuryPriceProvider? treasuryProvider = null, ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<(bool Ok, string? Error, AddTransactionResponse? Data)> ExecuteAsync(
        string uid,
        AddTransactionRequest req,
        CancellationToken ct, PortfolioAttempt? attempt = null)
    {
        if (string.IsNullOrWhiteSpace(req.Date) || req.Date.Trim().Length != 10)
            return (false, "Data da transação deve estar no formato YYYY-MM-DD.", null);

        if (string.IsNullOrWhiteSpace(req.Type) || !PortfolioConstants.ValidTransactionTypes.Contains(req.Type.Trim()))
            return (false, $"Tipo de transação inválido: {req.Type}.", null);

        if (string.IsNullOrWhiteSpace(req.AssetClass))
            return (false, "Classe de ativo obrigatória.", null);

        var normalizedAssetClass = PortfolioConstants.NormalizeAssetClass(req.AssetClass);
        var normalizedCurrency = PortfolioConstants.NormalizeCurrency(req.Currency, req.AssetClass);
        var time = ConsolidationContextHelper.Capture(clock);
        var now = time.Timestamp;
        var txId = PortfolioConsolidationEngine.SanitizeDocId($"tx_{time.Instant.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..6]}");
        var cleanTicker = string.IsNullOrWhiteSpace(req.Ticker) ? null : req.Ticker.Trim().ToUpperInvariant();
        var group = string.IsNullOrWhiteSpace(req.Group) ? InferGroup(req.Type.Trim()) : req.Group.Trim();

        var transaction = new PortfolioTransaction(
            Id: txId,
            OwnerId: uid,
            Date: req.Date.Trim(),
            Group: group,
            Type: req.Type.Trim(),
            Ticker: cleanTicker,
            AssetClass: normalizedAssetClass,
            Quantity: req.Quantity,
            UnitPrice: req.UnitPrice,
            TotalBrl: Math.Round(req.TotalBrl, 2),
            FeesBrl: Math.Round(req.FeesBrl ?? 0, 2),
            Status: string.IsNullOrWhiteSpace(req.Status) ? "Confirmado" : req.Status.Trim(),
            Notes: (req.Notes ?? string.Empty).Trim(),
            CustomProductId: req.CustomProductId,
            YieldCurve: req.YieldCurve,
            CreatedAt: now,
            UpdatedAt: now,
            Currency: normalizedCurrency,
            ExternalId: string.IsNullOrWhiteSpace(req.ExternalId) ? null : req.ExternalId.Trim(),
            EventFactor: req.EventFactor);

        var snapshot = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, "add", req, ct)).RequireCurrent(_releases);
        if (transaction.Type == "Compra" && !string.IsNullOrWhiteSpace(transaction.CustomProductId) &&
            !snapshot.CustomProducts.Any(product => product.Id == transaction.CustomProductId &&
                product.OwnerId == uid && string.Equals(product.Code.Trim(), cleanTicker, StringComparison.OrdinalIgnoreCase)))
            throw new PortfolioConflictException("Produto personalizado ausente ou divergente. Atualize a carteira.");
        if (transaction.Type == "Venda" && transaction.Quantity is > 0)
        {
            var held = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, snapshot.Transactions)
                .Where(a => string.Equals(a.Ticker, cleanTicker, StringComparison.OrdinalIgnoreCase)
                    && a.AssetClass == normalizedAssetClass).Sum(a => a.Quantity);
            if (held + 1e-8 < transaction.Quantity)
                throw new PortfolioConflictException("Quantidade disponível insuficiente para a venda.");
        }
        var allTransactions = snapshot.Transactions.Concat([transaction]).ToList();
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, ct);
        marketCtx = _releases.ForMutation(allTransactions, marketCtx);
        marketCtx = await TwrMarketRefresh.ExtendAtAsync(marketCtx, allTransactions, liveQuoteProvider, ct, time.Instant);
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, allTransactions, existingByTicker, marketCtx);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            allTransactions, consolidated, marketContext: marketCtx, previous: ConsolidationContextHelper.EligiblePrefix(snapshot, _releases))
            with { DividendRelease = _releases.Versions.Dividends };

        var receipt = attempt?.Confirm(transaction.Id, checked(snapshot.Coverage!.Revision + 1), consolidated.Count);
        await committer.CommitAsync(snapshot, [transaction], null, consolidated, summary, ct, receipt);
        return (true, null, new AddTransactionResponse(transaction, consolidated.Count, now, receipt));
    }

    internal static string InferGroup(string type) => type switch
    {
        "Compra" or "Venda" => "Negociação",
        "Aporte" or "Retirada" => "Fluxo externo",
        "Dividendo" or "Rendimento" or "JCP" => "Renda",
        "Desdobramento" or "Grupamento" or "Bonificação" => "Evento corporativo",
        _ => "Custo"
    };
}

public sealed class DeleteTransactionUseCase(IPortfolioReader reader, IPortfolioCommitter committer,
    IOperationReceipts receipts, ITreasuryPriceProvider? treasuryProvider = null,
    ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<(bool Found, DeleteTransactionResponse? Data)> ExecuteAsync(
        string uid,
        string transactionId,
        CancellationToken ct, PortfolioAttempt? attempt = null)
    {
        var snapshot = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, "delete", transactionId, ct)).RequireCurrent(_releases);
        var remaining = snapshot.Transactions.Where(t => t.Id != transactionId).ToList();
        if (remaining.Count == snapshot.Transactions.Count) return (false, null);
        var time = ConsolidationContextHelper.Capture(clock);
        var context = _releases.HasDailyPrices
            ? _releases.ForMutation(remaining, await ConsolidationContextHelper.BuildAsync(treasuryProvider, ct))
            : _releases.Versions.Dividends == null ? null : _releases.ForMutation(remaining, new());
        if (context != null) context = await TwrMarketRefresh.ExtendAtAsync(context, remaining, liveQuoteProvider, ct, time.Instant);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, remaining,
            snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase), context);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            remaining, assets, marketContext: context, previous: ConsolidationContextHelper.EligiblePrefix(snapshot, _releases))
            with { DividendRelease = _releases.Versions.Dividends };
        var receipt = attempt?.Confirm(transactionId, checked(snapshot.Coverage!.Revision + 1), assets.Count);
        await committer.CommitAsync(snapshot, [], transactionId, assets, summary, ct, receipt);
        var remainingAssets = assets.Count;
        return (true, new DeleteTransactionResponse(transactionId, remainingAssets, (clock ?? TimeProvider.System).GetUtcNow().ToString("O"), receipt));
    }
}

public sealed record TargetResult(bool Updated, long TargetRevision, Dictionary<string,double> ClassTargets, string? Error=null);

public sealed class UpdateClassTargetsUseCase(IClassTargets repository)
{
    public static readonly IReadOnlyList<string> Classes = Array.AsReadOnly(new[]{"Ações BR","FIIs","ETFs","BDRs","Stocks EUA","Cripto","Tesouro","Renda Fixa","Previdência / Outros"});

    public static Dictionary<string,double>? Normalize(Dictionary<string,double>? input)
    {
        if(input==null || input.Count==0)return null;
        var units=Classes.ToDictionary(k=>k,_=>0,StringComparer.Ordinal);
        foreach(var (key,value) in input)
        {
            if(!units.ContainsKey(key)||!double.IsFinite(value)||value<0||value>100)return null;
            // Parse the shortest round-trip decimal representation before half-up rounding.
            var amount=decimal.Parse(value.ToString("R",CultureInfo.InvariantCulture),NumberStyles.Float,CultureInfo.InvariantCulture);
            units[key]=(int)Math.Round(amount*100m,MidpointRounding.AwayFromZero);
        }
        var residue=10000-units.Values.Sum();
        if(Math.Abs(residue)>5)return null;
        var largest=Classes.OrderByDescending(k=>units[k]).First();
        units[largest]+=residue;
        return units.ToDictionary(p=>p.Key,p=>p.Value/100d,StringComparer.Ordinal);
    }

    public async Task<TargetResult> ExecuteAsync(string uid, UpdateTargetsRequest req,long expected,CancellationToken ct)
    {
        var targets=Normalize(req.ClassTargets);
        if(targets==null)return new(false,-1,[],"Verifique as classes e os percentuais. Após arredondar, a soma deve ficar entre 99,95% e 100,05%.");
        return await repository.SaveClassTargetsAsync(uid,targets,expected,ct);
    }
}

public sealed class ImportPortfolioUseCase(
    IPortfolioReader reader, IPortfolioCommitter committer, IOperationReceipts receipts,
    ITreasuryPriceProvider? treasuryProvider = null, ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    internal static PortfolioTransaction Map(string uid, AddTransactionRequest item, string now, string txId)
    {
        var normalizedClass = PortfolioConstants.NormalizeAssetClass(item.AssetClass);
        var normalizedCurrency = PortfolioConstants.NormalizeCurrency(item.Currency, item.AssetClass);
        return new PortfolioTransaction(
            Id: txId,
            OwnerId: uid,
            Date: item.Date.Trim(),
            Group: string.IsNullOrWhiteSpace(item.Group) ? AddTransactionUseCase.InferGroup(item.Type.Trim()) : item.Group.Trim(),
            Type: item.Type.Trim(),
            Ticker: string.IsNullOrWhiteSpace(item.Ticker) ? null : item.Ticker.Trim().ToUpperInvariant(),
            AssetClass: normalizedClass,
            Quantity: item.Quantity,
            UnitPrice: item.UnitPrice,
            // Investidor10 supplies the native USD total, including fractional cents.
            TotalBrl: normalizedCurrency == "USD" && item.ExternalId?.StartsWith("inv10:", StringComparison.Ordinal) == true
                ? item.TotalBrl : Math.Round(item.TotalBrl, 2),
            FeesBrl: Math.Round(item.FeesBrl ?? 0, 2),
            Status: string.IsNullOrWhiteSpace(item.Status) ? "Confirmado" : item.Status.Trim(),
            Notes: (item.Notes ?? string.Empty).Trim(),
            CustomProductId: item.CustomProductId,
            YieldCurve: item.YieldCurve,
            CreatedAt: now,
            UpdatedAt: now,
            Currency: normalizedCurrency,
            ExternalId: string.IsNullOrWhiteSpace(item.ExternalId) ? null : item.ExternalId.Trim(),
            EventFactor: item.EventFactor);
    }

    public async Task<(bool Ok, string? Error, ImportPortfolioResult? Data)> ExecuteAsync(
        string uid,
        ImportPortfolioRequest req,
        CancellationToken ct, PortfolioAttempt? attempt = null)
    {
        if (req.Transactions is null || req.Transactions.Count == 0)
            return (false, "Informe ao menos uma transação para importar.", null);

        if (req.Transactions.Count > 1000)
            return (false, "Limite máximo de 1000 transações por lote de importação.", null);

        var time = ConsolidationContextHelper.Capture(clock);
        var now = time.Timestamp;
        var incoming = new List<PortfolioTransaction>(req.Transactions.Count);
        var idx = 0;
        foreach (var item in req.Transactions)
        {
            if (string.IsNullOrWhiteSpace(item.Date) || item.Date.Trim().Length != 10)
                return (false, $"Transação #{idx + 1} com data inválida (esperado YYYY-MM-DD).", null);
            if (string.IsNullOrWhiteSpace(item.Type) || !PortfolioConstants.ValidTransactionTypes.Contains(item.Type.Trim()))
                return (false, $"Transação #{idx + 1} com tipo inválido: {item.Type}.", null);

            var txId = $"imp_{Guid.NewGuid():N}";
            incoming.Add(Map(uid, item, now, txId));
            idx++;
        }

        var snapshot = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, "import", req, ct)).RequireCurrent(_releases);
        var (newItems, skipped) = PortfolioConsolidationEngine.DeduplicateTransactions(snapshot.Transactions, incoming);

        var allTransactions = snapshot.Transactions.Concat(newItems).ToList();
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, ct);
        marketCtx = _releases.ForMutation(allTransactions, marketCtx);
        marketCtx = await TwrMarketRefresh.ExtendAtAsync(marketCtx, allTransactions, liveQuoteProvider, ct, time.Instant);
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, allTransactions, existingByTicker, marketCtx);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            allTransactions, consolidated, marketContext: marketCtx, previous: ConsolidationContextHelper.EligiblePrefix(snapshot, _releases))
            with { DividendRelease = _releases.Versions.Dividends };

        var receipt = attempt?.Confirm("import", checked(snapshot.Coverage!.Revision + 1), consolidated.Count);
        if (newItems.Count > 0 || receipt != null)
        {
            await committer.CommitAsync(snapshot, newItems, null, consolidated, summary, ct, receipt);
        }

        return (true, null, new ImportPortfolioResult(newItems.Count, skipped, consolidated.Count, now, receipt));
    }
}

public sealed class ExportPortfolioUseCase(IPortfolioReader repository, IPortfolioAlerts? alerts = null,
    PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public async Task<PortfolioExportResult> ExecuteAsync(string uid, string? format, CancellationToken ct)
    {
        var snapshot = (await repository.ReadCompleteAsync(uid, ct)).RequireComplete(uid).RequireCurrent(_releases);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var cleanFormat = string.Equals(format?.Trim(), "csv", StringComparison.OrdinalIgnoreCase) ? "csv" : "json";

        if (cleanFormat == "csv")
        {
            var sb = new StringBuilder();
            sb.AppendLine("date,group,type,ticker,assetClass,quantity,unitPrice,totalBrl,feesBrl,status,notes");
            foreach (var tx in snapshot.Transactions.OrderBy(t => t.Date, StringComparer.Ordinal))
            {
                sb.Append(EscapeCsv(tx.Date)).Append(',')
                  .Append(EscapeCsv(tx.Group)).Append(',')
                  .Append(EscapeCsv(tx.Type)).Append(',')
                  .Append(EscapeCsv(tx.Ticker ?? string.Empty)).Append(',')
                  .Append(EscapeCsv(tx.AssetClass)).Append(',')
                  .Append(tx.Quantity?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .Append(tx.UnitPrice?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .Append(tx.TotalBrl.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
                  .Append(tx.FeesBrl.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
                  .Append(EscapeCsv(tx.Status)).Append(',')
                  .AppendLine(EscapeCsv(tx.Notes));
            }

            return new PortfolioExportResult(
                Format: "csv",
                ContentType: "text/csv; charset=utf-8",
                FileName: $"comprei-no-topo-transactions-{stamp}.csv",
                Content: sb.ToString());
        }

        if (alerts is not null)
            snapshot = (snapshot with { PriceAlerts = await alerts.ReadAsync(uid, ct) }).RequireComplete(uid);
        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        return new PortfolioExportResult(
            Format: "json",
            ContentType: "application/json; charset=utf-8",
            FileName: $"comprei-no-topo-backup-{stamp}.json",
            Content: json);
    }

    private static string EscapeCsv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
        return value;
    }
}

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

public sealed class ReconcilePortfolioUseCase(
    IPortfolioReader reader, IPortfolioProjection projection, IOperationReceipts receipts,
    ITreasuryPriceProvider? treasuryProvider = null,
    ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    private static readonly HashSet<string> NonListedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Renda Fixa",
        "Tesouro",
        "Previdência / Outros"
    };

    public async Task<ReconcilePortfolioResult> ExecuteAsync(string uid, CancellationToken ct, PortfolioAttempt? attempt = null)
    {
        var snapshot = await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, "reconcile", "reconcile", ct);
        var time = ConsolidationContextHelper.Capture(clock);
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, ct);

        if (liveQuoteProvider is not null)
        {
            var listedTickers = snapshot.Transactions
                .Where(t => !string.IsNullOrWhiteSpace(t.Ticker) &&
                            !NonListedClasses.Contains(PortfolioConstants.NormalizeAssetClass(t.AssetClass)))
                .Select(t => t.Ticker!.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (listedTickers.Count > 0)
            {
                try
                {
                    using var enrichCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    enrichCts.CancelAfter(TimeSpan.FromSeconds(15));

                    var hasPtax = marketCtx.MonthlyUsdBrl is { Count: > 0 };
                    var eventsTask = liveQuoteProvider.GetCorporateEventsBatchAsync(listedTickers, enrichCts.Token);
                    var closesRequest = hasPtax
                        ? listedTickers
                        : listedTickers.Append("USDBRL=X").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var closesTask = liveQuoteProvider.GetMonthlyClosesBatchAsync(closesRequest, enrichCts.Token);
                    await Task.WhenAll(eventsTask, closesTask);

                    var divByTicker = new Dictionary<string, List<HistoricalDividendEvent>>(StringComparer.OrdinalIgnoreCase);
                    var splitsByTicker = new Dictionary<string, List<HistoricalSplitEvent>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (ticker, evList) in eventsTask.Result)
                    {
                        var divs = new List<HistoricalDividendEvent>();
                        var splits = new List<HistoricalSplitEvent>();
                        foreach (var ev in evList)
                        {
                            if (!DateOnly.TryParseExact(ev.ExDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exDate))
                                continue;

                            var isDiv = ev.Kind.Equals("dividend", StringComparison.OrdinalIgnoreCase);
                            var isJcp = ev.Kind.Equals("jcp", StringComparison.OrdinalIgnoreCase);
                            if ((isDiv || isJcp) && ev.AmountPerShare is > 0)
                            {
                                DateOnly? payDate = null;
                                if (!string.IsNullOrWhiteSpace(ev.PaymentDate) &&
                                    DateOnly.TryParseExact(ev.PaymentDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var pd))
                                {
                                    payDate = pd;
                                }
                                divs.Add(new HistoricalDividendEvent(
                                    exDate,
                                    ev.AmountPerShare.Value,
                                    ev.Currency,
                                    isJcp,
                                    payDate,
                                    ev.Source,
                                    ev.Label, ev.PublicEventId ?? ev.Id, ev.Installment, ev.Revision, ev.Announcement, ev.RecordDate));
                            }
                            else if ((ev.Kind.Equals("split", StringComparison.OrdinalIgnoreCase) ||
                                      ev.Kind.Equals("bonus", StringComparison.OrdinalIgnoreCase)) &&
                                     ev.Numerator is > 0 && ev.Denominator is > 0)
                            {
                                var factor = ev.Numerator.Value / ev.Denominator.Value;
                                if (factor > 0 && Math.Abs(factor - 1.0) > 0.005)
                                {
                                    splits.Add(new HistoricalSplitEvent(exDate, factor));
                                }
                            }
                        }
                        if (_releases.Supplement(ticker, divs)) marketCtx = marketCtx with { IncomeUnavailable = true };
                        if (evList.Count > 0 || divs.Count > 0)
                        {
                            divByTicker[ticker] = CorporateDividendCanonicalizer.Canonicalize(divs, ticker: ticker);
                        }
                        if (splits.Count > 0) splitsByTicker[ticker] = splits;
                    }

                    foreach (var ticker in listedTickers.Where(t => !eventsTask.Result.ContainsKey(t)))
                    {
                        var partial = new List<HistoricalDividendEvent>();
                        if (!_releases.Supplement(ticker, partial)) continue;
                        divByTicker[ticker] = partial;
                        marketCtx = marketCtx with { IncomeUnavailable = true };
                    }

                    IReadOnlyDictionary<string, double>? resolvedUsdBrl = hasPtax
                        ? marketCtx.MonthlyUsdBrl
                        : (closesTask.Result.TryGetValue("USDBRL=X", out var yahooUsdBrl) ? yahooUsdBrl : null);
                    marketCtx = marketCtx with
                    {
                        CorporateDividendsByTicker = divByTicker,
                        CorporateSplitsByTicker = splitsByTicker,
                        MonthlyClosesByTicker = closesTask.Result,
                        MonthlyUsdBrl = resolvedUsdBrl,
                        IncomeOverrides = snapshot.CorporateEventOverrides,
                        FxSource = hasPtax ? "sgs1.monthly" : "yahoo.monthly"
                    };
                }
                catch
                {
                    ct.ThrowIfCancellationRequested();
                    marketCtx = marketCtx with { IncomeUnavailable = true };
                }
            }
        }

        marketCtx = _releases.Attach(snapshot.Transactions, marketCtx);
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, snapshot.Transactions, existingByTicker, marketCtx);

        if (liveQuoteProvider is not null && consolidated.Count > 0)
        {
            consolidated = await EnrichWithLiveQuotesAsync(consolidated, snapshot.Transactions, marketCtx, liveQuoteProvider, time, ct);
        }

        var version = _releases.Versions.Dividends;
        if (version != null && snapshot.Transactions.Any(t => t.Ticker != null && _releases.Applies(t.Ticker) &&
            marketCtx.CorporateDividendsByTicker?.ContainsKey(t.Ticker) != true))
            throw new PortfolioConflictException("Base de proventos incompleta. Reconciliação não publicada.");
        var previous = ConsolidationContextHelper.EligiblePrefix(snapshot, _releases);
        var attached = marketCtx;
        attached = await TwrMarketRefresh.ExtendAtAsync(attached, snapshot.Transactions, liveQuoteProvider, ct, time.Instant);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time, snapshot.Transactions, consolidated, marketContext: attached, previous: previous)
            with { DividendRelease = version };

        var receipt = attempt?.Confirm("reconcile", checked(snapshot.Coverage!.Revision + 1), consolidated.Count);
        await projection.PublishProjectionAsync(snapshot, consolidated, summary, receipt, ct);

        return new ReconcilePortfolioResult(
            ConsolidatedAssetsCount: consolidated.Count,
            MonthlyHistoryPoints: summary.MonthlyHistory.Count,
            TotalBalanceBrl: summary.TotalBalanceBrl,
            TotalInvestedBrl: summary.TotalInvestedBrl,
            ReconciledAt: summary.UpdatedAt,
            Receipt: receipt);
    }

    private static async Task<List<PortfolioAsset>> EnrichWithLiveQuotesAsync(
        List<PortfolioAsset> assets,
        IReadOnlyList<PortfolioTransaction> allTransactions,
        ConsolidationMarketContext marketCtx,
        ILiveQuoteProvider provider,
        ConsolidationTime time,
        CancellationToken ct)
    {
        var listedTickers = assets
            .Where(a => !NonListedClasses.Contains(a.AssetClass))
            .Select(a => a.Ticker.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (listedTickers.Count == 0) return assets;

        var quotes = new Dictionary<string, LiveQuoteEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var requestList = listedTickers.Append("USDBRL=X").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var chunk in requestList.Chunk(25))
            {
                var batch = await provider.GetQuotesAsync(chunk, ct);
                foreach (var kv in batch)
                {
                    if(kv.Value.Clock?.Operational==true)quotes[kv.Key] = kv.Value;
                }
            }
        }
        catch
        {
            return assets;
        }

        var usdBrl = quotes.TryGetValue("USDBRL=X", out var fxQuote) && fxQuote.Price > 0
            ? fxQuote.Price
            : 0;

        var txsByTicker = allTransactions
            .Where(t => !string.IsNullOrWhiteSpace(t.Ticker))
            .OrderBy(t => t.Date, StringComparer.Ordinal)
            .GroupBy(t => t.Ticker!.Trim().ToUpperInvariant(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var asOfDate = marketCtx.AsOfDate ?? DateOnly.FromDateTime(time.Instant.UtcDateTime);

        var enriched = new List<PortfolioAsset>(assets.Count);
        foreach (var asset in assets)
        {
            if (NonListedClasses.Contains(asset.AssetClass) ||
                !quotes.TryGetValue(asset.Ticker, out var q) ||
                q.Price <= 0)
            {
                enriched.Add(asset);
                continue;
            }

            var isCryptoInBrl = asset.AssetClass.Equals("Cripto", StringComparison.OrdinalIgnoreCase) &&
                                asset.Currency.Equals("BRL", StringComparison.OrdinalIgnoreCase) &&
                                q.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);

            var unitPrice = isCryptoInBrl ? q.Price * usdBrl : q.Price;
            var isUsdAsset = asset.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);
            var fxRate = isUsdAsset ? usdBrl : 1.0;
            var balanceNative = Math.Round(asset.Quantity * unitPrice, 2);
            var balanceBrl = Math.Round(balanceNative * fxRate, 2);
            var investedBrl = asset.InvestedBrl;
            if ((!isCryptoInBrl && !q.Currency.Equals(asset.Currency,StringComparison.OrdinalIgnoreCase)) ||
                ((isCryptoInBrl || isUsdAsset) && usdBrl<=0))
            {
                enriched.Add(asset);
                continue;
            }
            var assetTxs = txsByTicker.GetValueOrDefault(asset.Ticker) ?? [];
            List<HistoricalDividendEvent>? corpDivs = null;
            marketCtx.CorporateDividendsByTicker?.TryGetValue(asset.Ticker, out corpDivs);
            IReadOnlyDictionary<string, double>? monthlyCloses = null;
            marketCtx.MonthlyClosesByTicker?.TryGetValue(asset.Ticker, out monthlyCloses);

            var prof = PortfolioProfitabilityEngine.ComputeListedAssetProfitability(
                assetTxs,
                balanceBrl,
                investedBrl,
                fxRate,
                isUsdAsset,
                asOfDate,
                currentPriceNative: unitPrice,
                corporateDividends: corpDivs,
                monthlyClosesNative: monthlyCloses,
                monthlyUsdBrl: marketCtx.MonthlyUsdBrl,
                assetClass: asset.AssetClass,
                ticker: asset.Ticker);

            enriched.Add(asset with
            {
                CurrentPrice = Math.Round(unitPrice, 4),
                FxRate = fxRate,
                BalanceNative = balanceNative,
                BalanceBrl = balanceBrl,
                InvestedBrl = investedBrl,
                DailyChangePct = q.ChangePct.HasValue ? Math.Round(q.ChangePct.Value, 2) : null,
                Pricing = asset.Pricing! with {Method="market",AsOf=q.UpdatedAt, ValueBrl=balanceBrl,
                    Reason=asset.Pricing.CostBrl==null?"missing_cost_fx":null},
                VariationPct = asset.Pricing.CostBrl==null?null:prof.VariationPct,
                ProfitabilityPct = asset.Pricing.CostBrl==null?null:prof.ProfitabilityPct,
                TotalDividendsBrl = prof.TotalDividendsBrl,
                ProfitabilityMethod = asset.Pricing.CostBrl==null?"unavailable":prof.ProfitabilityMethod
            });
        }

        return enriched.OrderByDescending(a => a.BalanceBrl).ToList();
    }
}

public sealed class UpdateAssetValuationUseCase(
    IPortfolioReader reader, IPortfolioProjection projection, IOperationReceipts receipts,
    ITreasuryPriceProvider? treasuryProvider = null, ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<ValuationResult> ExecuteAsync(
        string uid,
        string ticker,
        UpdateAssetValuationRequest req,
        CancellationToken ct, bool preview=false, long? restore=null, long? expected=null, string? maturity=null, PortfolioAttempt? attempt = null)
    {
        if (string.IsNullOrWhiteSpace(ticker))
            return new(false, "Ticker obrigatório.", null);

        if (req.ManualBalanceBrl is < 0)
            return new(false, "Saldo manual não pode ser negativo.", null);

        var cleanTicker = ticker.Trim().ToUpperInvariant();
        var intent = new ValuationIntent(cleanTicker, req, restore, expected, maturity);
        var snapshot = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, preview ? null : attempt,
            "valuation", intent, ct)).RequireCurrent(_releases);
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);

        if (!existingByTicker.TryGetValue(cleanTicker, out var current))
            return new(false, $"Ativo '{cleanTicker}' não encontrado na carteira.", null);

        if(snapshot.Transactions.Where(t=>string.Equals(t.Ticker?.Trim(),cleanTicker,StringComparison.OrdinalIgnoreCase))
            .Select(t=>t.CustomProductId).Where(id=>!string.IsNullOrWhiteSpace(id)).Distinct().Take(2).Count()>1)
            return new(false,"Código associado a mais de um contrato. Separe os lançamentos.",null);
        if(current.OwnerId!=uid || current.AssetClass is not ("Renda Fixa" or "Previdência / Outros" or "Tesouro"))
            return new(false,"A classe não permite ajustes manuais.",null);
        var version=current.Pricing?.Version??0;
        if(expected.HasValue && expected!=version) throw new PortfolioConflictException("Avaliação alterada. Recarregue.");
        var history=current.Pricing?.History.ToList()??[];
        if(restore is {} wanted)
        {
            var prior=history.SingleOrDefault(x=>x.Version==wanted && x.ProductId==current.CustomProductId);
            if(prior==null) return new(false,"Versão inexistente.",null);
            req=new(prior.ManualBrl,prior.Curve,prior.Name,prior.ManualBrl==null);
            maturity=prior.Maturity;
        }
        if(req.ClearManualBalance && req.ManualBalanceBrl.HasValue ||
            req.YieldCurve is {} curve && (!AssetPricing.Valid(curve) || current.AssetClass=="Tesouro") ||
            maturity!=null && !DateOnly.TryParseExact(maturity,"yyyy-MM-dd",out _))
            return new(false,"Parâmetros de avaliação inválidos.",null);
        if(history.Count>=200) return new(false,"Histórico cheio. Preserve as versões antes de continuar.",null);
        history.Add(AssetPricing.Capture(current));
        var time = ConsolidationContextHelper.Capture(clock);
        var date = time.BusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var basis=new PricingBasis("manual",restore.HasValue?history.Single(x=>x.Version==restore).AsOf:
            req.ManualBalanceBrl.HasValue?date:current.Pricing?.AsOf??date,null,null,null,
            version+1,restore.HasValue?maturity:maturity??current.Pricing?.Maturity,history);
        existingByTicker[cleanTicker] = current with
        {
            ManualBalanceBrl = req.ClearManualBalance ? null : (req.ManualBalanceBrl ?? current.ManualBalanceBrl),
            Pricing=basis,
            YieldCurve = restore.HasValue?req.YieldCurve:req.YieldCurve ?? current.YieldCurve,
            Name = string.IsNullOrWhiteSpace(req.Name) ? current.Name : req.Name.Trim()
        };

        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, ct);
        marketCtx = _releases.ForMutation(snapshot.Transactions, marketCtx);
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, snapshot.Transactions, existingByTicker, marketCtx);
        var updated = consolidated.FirstOrDefault(a => a.Ticker.Equals(cleanTicker, StringComparison.OrdinalIgnoreCase));
        if(updated==null || updated.CustomProductId!=current.CustomProductId) return new(false,"Contrato divergente ou encerrado.",null);
        if(preview) return new(true,null,updated);
        marketCtx = await TwrMarketRefresh.ExtendAtAsync(marketCtx, snapshot.Transactions, liveQuoteProvider, ct, time.Instant);
        consolidated=snapshot.Assets.Select(a=>a.Id==current.Id?updated:a).ToList();
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            snapshot.Transactions, consolidated, marketContext: marketCtx, previous: ConsolidationContextHelper.EligiblePrefix(snapshot, _releases))
            with { DividendRelease = _releases.Versions.Dividends };
        var receipt = attempt?.Confirm(cleanTicker, checked(snapshot.Coverage!.Revision + 1), consolidated.Count);
        await projection.PublishProjectionAsync(snapshot, consolidated, summary, receipt, ct);
        return new(true, null, updated, receipt);
    }
}
